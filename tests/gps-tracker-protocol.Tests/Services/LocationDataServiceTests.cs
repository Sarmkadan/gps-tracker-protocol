#nullable enable

using FluentAssertions;
using GpsTrackerProtocol.Data;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;
using GpsTrackerProtocol.Services;
using GpsTrackerProtocol.Utilities;
using Xunit;

namespace GpsTrackerProtocol.Tests.Services;

/// <summary>
/// Test class for LocationDataService that verifies storage, history, time-range,
/// travel distance and cleanup behaviour against the in-memory repositories.
/// </summary>
public class LocationDataServiceTests
{
    private const string DEVICE_ID = "device-1";
    private static readonly DateTime BASE_TIME = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly InMemoryUnitOfWork _unitOfWork;
    private readonly LocationDataService _service;

    /// <summary>
    /// Initializes a new instance of the LocationDataServiceTests class with a fresh in-memory unit of work.
    /// </summary>
    public LocationDataServiceTests()
    {
        _unitOfWork = new InMemoryUnitOfWork();
        _service = new LocationDataService(_unitOfWork);
    }

    /// <summary>
    /// Registers a device with the given identifier in the in-memory device repository.
    /// </summary>
    private async Task RegisterDeviceAsync(string deviceId)
    {
        await _unitOfWork.Devices.CreateAsync(new Device
        {
            Id = deviceId,
            Imei = "123456789012345"
        });
    }

    /// <summary>
    /// Builds a location for the test device at the given coordinates and timestamp.
    /// </summary>
    private static LocationData CreateLocation(double latitude, double longitude, DateTime timestamp, string deviceId = DEVICE_ID) =>
        new()
        {
            DeviceId = deviceId,
            Latitude = latitude,
            Longitude = longitude,
            Timestamp = timestamp
        };

    /// <summary>
    /// Tests that storing a location for an unregistered device throws a DeviceException and stores nothing.
    /// </summary>
    [Fact]
    public async Task StoreLocationAsync_ShouldThrowDeviceException_WhenDeviceIsNotRegistered()
    {
        // Arrange
        var location = CreateLocation(40.7128, -74.0060, BASE_TIME, "unknown-device");

        // Act
        Func<Task> act = () => _service.StoreLocationAsync(location);

        // Assert
        await act.Should().ThrowAsync<DeviceException>();
        (await _unitOfWork.LocationData.GetByDeviceIdAsync("unknown-device")).Should().BeEmpty();
    }

    /// <summary>
    /// Tests that storing a location with out-of-range coordinates throws a ValidationException and stores nothing.
    /// </summary>
    [Fact]
    public async Task StoreLocationAsync_ShouldThrowValidationException_WhenCoordinatesAreInvalid()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);
        var location = CreateLocation(91.0, -74.0060, BASE_TIME);

        // Act
        Func<Task> act = () => _service.StoreLocationAsync(location);

        // Assert
        await act.Should().ThrowAsync<ValidationException>();
        (await _unitOfWork.LocationData.GetByDeviceIdAsync(DEVICE_ID)).Should().BeEmpty();
    }

    /// <summary>
    /// Tests that a location with a default timestamp is stamped with the current UTC time.
    /// </summary>
    [Fact]
    public async Task StoreLocationAsync_ShouldSetTimestampToUtcNow_WhenTimestampIsDefault()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);
        var location = CreateLocation(40.7128, -74.0060, default);

        // Act
        var before = DateTime.UtcNow;
        var stored = await _service.StoreLocationAsync(location);
        var after = DateTime.UtcNow;

        // Assert
        stored.Timestamp.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    /// <summary>
    /// Tests that storing a location updates the device heartbeat and persists the device through the unit of work.
    /// </summary>
    [Fact]
    public async Task StoreLocationAsync_ShouldUpdateDeviceHeartbeatAndPersistDevice_WhenStored()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);
        var before = DateTime.UtcNow;

        // Act
        await _service.StoreLocationAsync(CreateLocation(40.7128, -74.0060, BASE_TIME));

        // Assert
        var device = await _unitOfWork.Devices.GetByIdAsync(DEVICE_ID);
        device.Should().NotBeNull();
        device!.Status.Should().Be(DeviceStatus.Online);
        device.ConnectionCount.Should().Be(1);
        device.LastSeen.Should().BeOnOrAfter(before);
    }

    /// <summary>
    /// Tests that location history is returned ordered by timestamp, newest first.
    /// </summary>
    [Fact]
    public async Task GetLocationHistoryAsync_ShouldOrderByTimestampDescending()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);
        await _unitOfWork.LocationData.CreateAsync(CreateLocation(40.0, -74.0, BASE_TIME.AddMinutes(1)));
        await _unitOfWork.LocationData.CreateAsync(CreateLocation(40.1, -74.0, BASE_TIME.AddMinutes(3)));
        await _unitOfWork.LocationData.CreateAsync(CreateLocation(40.2, -74.0, BASE_TIME.AddMinutes(2)));

        // Act
        var history = (await _service.GetLocationHistoryAsync(DEVICE_ID, 10)).ToList();

        // Assert
        history.Select(l => l.Timestamp).Should().BeInDescendingOrder();
        history.Should().HaveCount(3);
    }

    /// <summary>
    /// Tests that location history is capped at MAX_LOCATION_HISTORY even when a larger limit is requested.
    /// </summary>
    [Fact]
    public async Task GetLocationHistoryAsync_ShouldCapAtMaxLocationHistory_WhenLimitIsLarger()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);
        var total = ConfigConstants.MAX_LOCATION_HISTORY + 1;
        for (int i = 0; i < total; i++)
        {
            await _unitOfWork.LocationData.CreateAsync(CreateLocation(40.0, -74.0, BASE_TIME.AddSeconds(i)));
        }

        // Act
        var history = (await _service.GetLocationHistoryAsync(DEVICE_ID, total + 1000)).ToList();

        // Assert
        history.Should().HaveCount(ConfigConstants.MAX_LOCATION_HISTORY);
        history[0].Timestamp.Should().Be(BASE_TIME.AddSeconds(total - 1));
    }

    /// <summary>
    /// Tests that a time range where start is not before end is rejected.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GetLocationsByTimeRangeAsync_ShouldThrowArgumentException_WhenStartIsNotBeforeEnd(int offsetMinutes)
    {
        // Arrange
        var start = BASE_TIME;
        var end = offsetMinutes == 0 ? BASE_TIME : BASE_TIME.AddMinutes(-offsetMinutes);

        // Act
        Func<Task> act = () => _service.GetLocationsByTimeRangeAsync(DEVICE_ID, start, end);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>();
    }

    /// <summary>
    /// Tests that travel distance sums the legs in time order even when points are stored in reverse order,
    /// and matches a manual Haversine sum over the same legs.
    /// </summary>
    [Fact]
    public async Task CalculateTravelDistanceAsync_ShouldSumLegsInTimeOrder_WhenPointsAreStoredInReverse()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);
        var a = CreateLocation(40.7128, -74.0060, BASE_TIME);
        var b = CreateLocation(40.7580, -73.9855, BASE_TIME.AddMinutes(10));
        var c = CreateLocation(40.8000, -73.9500, BASE_TIME.AddMinutes(20));

        await _unitOfWork.LocationData.CreateAsync(c);
        await _unitOfWork.LocationData.CreateAsync(b);
        await _unitOfWork.LocationData.CreateAsync(a);

        var expected =
            GpsUtilities.CalculateDistanceKm(a.Latitude, a.Longitude, b.Latitude, b.Longitude) +
            GpsUtilities.CalculateDistanceKm(b.Latitude, b.Longitude, c.Latitude, c.Longitude);

        // Act
        var distance = await _service.CalculateTravelDistanceAsync(DEVICE_ID, BASE_TIME, BASE_TIME.AddHours(1));

        // Assert
        distance.Should().BeApproximately(expected, 1e-6);
        distance.Should().BeGreaterThan(0);
    }

    /// <summary>
    /// Tests that travel distance is 0 when the device has no locations in the period.
    /// </summary>
    [Fact]
    public async Task CalculateTravelDistanceAsync_ShouldReturnZero_WhenNoLocations()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);

        // Act
        var distance = await _service.CalculateTravelDistanceAsync(DEVICE_ID, BASE_TIME, BASE_TIME.AddHours(1));

        // Assert
        distance.Should().Be(0);
    }

    /// <summary>
    /// Tests that travel distance is 0 when only one location exists in the period.
    /// </summary>
    [Fact]
    public async Task CalculateTravelDistanceAsync_ShouldReturnZero_WhenFewerThanTwoLocations()
    {
        // Arrange
        await RegisterDeviceAsync(DEVICE_ID);
        await _unitOfWork.LocationData.CreateAsync(CreateLocation(40.7128, -74.0060, BASE_TIME));

        // Act
        var distance = await _service.CalculateTravelDistanceAsync(DEVICE_ID, BASE_TIME, BASE_TIME.AddHours(1));

        // Assert
        distance.Should().Be(0);
    }

    /// <summary>
    /// Tests that cleanup rejects a threshold date in the future.
    /// </summary>
    [Fact]
    public async Task CleanupOldDataAsync_ShouldThrowArgumentException_WhenDateIsInFuture()
    {
        // Act
        Func<Task> act = () => _service.CleanupOldDataAsync(DateTime.UtcNow.AddDays(1));

        // Assert
        await act.Should().ThrowAsync<ArgumentException>();
    }
}
