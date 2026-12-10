#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// GT06 Protocol Parser unit tests
// =====================================================================

namespace GpsTrackerProtocol.Tests.Parsers;

using System.Buffers.Binary;
using FluentAssertions;
using Xunit;

using GpsTrackerProtocol.Parsers;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;

/// <summary>
/// Unit tests for Gt06ProtocolParser location (0x12) frame decoding.
/// </summary>
public class Gt06ProtocolParserTests
{
    private readonly Gt06ProtocolParser _parser = new();

    [Fact]
    public void Parse_ShouldDecodeCoordinatesSpeedAndCourse_WhenNorthEastFrame()
    {
        // Arrange: 40.7128 N, 74.0060 E, 60 km/h, course 270 with the N bit (0x0400) set and the E bit clear
        byte[] frame = BuildFrame(month: 12, rawLatitude: 73283040, rawLongitude: 133210800, speedKmh: 60, courseStatus: 0x050E);

        // Act
        var result = _parser.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        LocationData location = result.Value!;
        location.Latitude.Should().BeApproximately(40.7128, 0.000001);
        location.Longitude.Should().BeApproximately(74.0060, 0.000001);
        location.Speed.Should().Be(60);
        location.Bearing.Should().Be(270);
        location.Timestamp.Should().Be(new DateTime(2025, 12, 10, 14, 30, 45, DateTimeKind.Utc));
        location.Protocol.Should().Be(ProtocolType.GT06);
    }

    [Fact]
    public void Parse_ShouldNegateCoordinates_WhenSouthAndWestBitsAreClear()
    {
        // Arrange: 33.8688 S, 151.2093 W. The N bit (0x0400) is clear for south, the W bit (0x0800) is set for west.
        // Course 90 is in the low 10 bits.
        byte[] frame = BuildFrame(month: 12, rawLatitude: 60963840, rawLongitude: 272176740, speedKmh: 45, courseStatus: 0x085A);

        // Act
        var result = _parser.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        LocationData location = result.Value!;
        location.Latitude.Should().BeApproximately(-33.8688, 0.000001);
        location.Longitude.Should().BeApproximately(-151.2093, 0.000001);
        location.Speed.Should().Be(45);
        location.Bearing.Should().Be(90);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)13)]
    public void Parse_ShouldReturnInvalidTimestampFailure_WhenMonthIsOutOfRange(byte month)
    {
        // Arrange
        byte[] frame = BuildFrame(month: month, rawLatitude: 73283040, rawLongitude: 133210800, speedKmh: 0, courseStatus: 0x050E);

        // Act
        var result = _parser.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error!.Value.ErrorCode.Should().Be("INVALID_TIMESTAMP");

        _parser.TryParse(frame, out LocationData? location).Should().BeFalse();
        location.Should().BeNull();
    }

    /// <summary>
    /// Builds a 36-byte GT06 0x12 frame with the datetime fixed at 2025-12-10 14:30:45 (month is parameterised).
    /// The checksum is the XOR of bytes 2..32, stored at byte 33, as the parser expects.
    /// </summary>
    private static byte[] BuildFrame(byte month, uint rawLatitude, uint rawLongitude, byte speedKmh, ushort courseStatus)
    {
        byte[] frame = new byte[36];
        frame[0] = 0x78;
        frame[1] = 0x78;
        frame[2] = 0x1F;
        frame[3] = 0x12;
        frame[4] = 25; // year, years since 2000
        frame[5] = month;
        frame[6] = 10;
        frame[7] = 14;
        frame[8] = 30;
        frame[9] = 45;
        frame[10] = 0x08; // GPS info
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(11), rawLatitude);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(15), rawLongitude);
        frame[19] = speedKmh;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(20), courseStatus);

        byte checksum = 0;
        for (int i = 2; i <= 32; i++)
        {
            checksum ^= frame[i];
        }

        frame[33] = checksum;
        frame[34] = 0x0D;
        frame[35] = 0x0A;
        return frame;
    }
}
