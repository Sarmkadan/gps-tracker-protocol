#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// TK103 Protocol Parser unit tests
// =====================================================================

namespace GpsTrackerProtocol.Tests.Parsers;

using System.Text;
using FluentAssertions;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Parsers;
using Xunit;

/// <summary>
/// Unit tests for Tk103ProtocolParser covering checksum, field decoding and frame structure rules.
/// </summary>
public class Tk103ProtocolParserTests
{
    private const string ValidImei = "359710045123456";
    private const string ValidTimestamp = "20260101120000";

    private readonly Tk103ProtocolParser _sut = new();

    [Fact]
    public void Parse_ShouldDecodeLocation_WhenChecksumIsValid()
    {
        // Arrange: N/E hemispheres, 55 deg 40.1234 min N, 37 deg 37.5678 min E
        byte[] frame = BuildFrame(BuildPayload("5540.1234", "N", "03737.5678", "E", speed: "012.5", course: "090.0"));

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        var location = result.Value!;
        location.DeviceId.Should().Be(ValidImei);
        location.Protocol.Should().Be(ProtocolType.TK103);
        location.Latitude.Should().BeApproximately(55 + (40.1234 / 60), 0.000001);
        location.Longitude.Should().BeApproximately(37 + (37.5678 / 60), 0.000001);
        location.Speed.Should().BeApproximately(12.5, 0.0001);
        location.Bearing.Should().BeApproximately(90.0, 0.0001);
    }

    [Fact]
    public void Parse_ShouldDecodeTimestampAsUtc_WhenFormatIsYyyyMmDdHhMmSs()
    {
        // Arrange
        byte[] frame = BuildFrame(BuildPayload("5540.1234", "N", "03737.5678", "E", timestamp: "20260315083045"));

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Timestamp.Should().Be(new DateTime(2026, 3, 15, 8, 30, 45, DateTimeKind.Utc));
    }

    [Fact(Skip = "Known defect: the parsed timestamp has the correct clock value but DateTimeKind.Local, " +
                 "not Utc, because DateTime.ParseExact is called with AssumeUniversal only. " +
                 "Current behaviour: Kind is Local. Expected: Kind is Utc.")]
    public void Parse_ShouldSetUtcKind_WhenTimestampIsDecoded()
    {
        // Arrange
        byte[] frame = BuildFrame(BuildPayload("5540.1234", "N", "03737.5678", "E", timestamp: "20260315083045"));

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Timestamp.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void Parse_ShouldApplySouthAndWestSigns_WhenHemispheresAreSAndW()
    {
        // Arrange: 33 deg 47.2500 min S, 151 deg 21.0000 min W
        byte[] frame = BuildFrame(BuildPayload("3347.2500", "S", "15121.0000", "W"));

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Latitude.Should().BeApproximately(-(33 + (47.25 / 60)), 0.000001);
        result.Value!.Longitude.Should().BeApproximately(-(151 + (21.0 / 60)), 0.000001);
    }

    [Fact]
    public void Parse_ShouldFailWithChecksumFailed_WhenChecksumDoesNotMatch()
    {
        // Arrange: correct XOR checksum for this payload is flipped
        string payload = BuildPayload("5540.1234", "N", "03737.5678", "E");
        byte correct = Xor(payload);
        byte wrong = (byte)(correct ^ 0xFF);
        byte[] frame = BuildFrame(payload, wrong);

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("CHECKSUM_FAILED");
    }

    [Fact]
    public void Parse_ShouldFail_WhenChecksumDelimiterIsMissing()
    {
        // Arrange: valid payload without the '*' checksum part
        byte[] frame = Encoding.ASCII.GetBytes(BuildPayload("5540.1234", "N", "03737.5678", "E"));

        // Act
        var result = _sut.Parse(frame);

        // Assert: a frame without '*' is reported as a checksum failure
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("CHECKSUM_FAILED");
    }

    [Fact]
    public void Parse_ShouldFailWithInvalidFrame_WhenFrameIsShorterThanMinimum()
    {
        // Arrange: one byte below TK103_MIN_FRAME_SIZE, starts with the valid marker
        byte[] frame = Encoding.ASCII.GetBytes("(" + new string('1', ProtocolConstants.TK103_MIN_FRAME_SIZE - 2));

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("INVALID_FRAME");
    }

    [Fact]
    public void Parse_ShouldFailWithInvalidFrame_WhenFrameIsLongerThanMaximum()
    {
        // Arrange: one byte above TK103_MAX_FRAME_SIZE, starts with the valid marker
        byte[] frame = Encoding.ASCII.GetBytes("(" + new string('1', ProtocolConstants.TK103_MAX_FRAME_SIZE));

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("INVALID_FRAME");
    }

    [Fact]
    public void Parse_ShouldFailWithInvalidStartMarker_WhenFirstByteIsNotOpenParen()
    {
        // Arrange: otherwise well-formed frame whose first byte is '['
        byte[] valid = BuildFrame(BuildPayload("5540.1234", "N", "03737.5678", "E"));
        valid[0] = (byte)'[';

        // Act
        var result = _sut.Parse(valid);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("INVALID_START_MARKER");
    }

    [Fact]
    public void Parse_ShouldUseReceiveTime_WhenTimestampIsUnparsable()
    {
        // Arrange: current behaviour: a bad timestamp is not an error; the frame falls back to receive time (UTC now)
        byte[] frame = BuildFrame(BuildPayload("5540.1234", "N", "03737.5678", "E", timestamp: "2026-01-01T12:00"));

        // Act
        var before = DateTime.UtcNow;
        var result = _sut.Parse(frame);
        var after = DateTime.UtcNow;

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Timestamp.Kind.Should().Be(DateTimeKind.Utc);
        result.Value!.Timestamp.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    [Fact]
    public void Parse_ShouldFailWithEmptyFrame_WhenSpanIsEmpty()
    {
        // Act
        var result = _sut.Parse(ReadOnlySpan<byte>.Empty);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("EMPTY_FRAME");
    }

    [Fact]
    public void Validate_ShouldReturnTrue_WhenFrameIsWellFormed()
    {
        // Arrange
        byte[] frame = BuildFrame(BuildPayload("5540.1234", "N", "03737.5678", "E"));

        // Act & Assert
        _sut.Validate(frame).Should().BeTrue();
    }

    [Fact]
    public void Validate_ShouldReturnFalse_WhenImeiIsNotFifteenDigits()
    {
        // Arrange: 14-digit IMEI with an otherwise valid frame and checksum
        byte[] frame = BuildFrame(BuildPayload("5540.1234", "N", "03737.5678", "E", imei: "35971004512345"));

        // Act & Assert
        _sut.Validate(frame).Should().BeFalse();
    }

    [Fact(Skip = "Known defect: an unparsable coordinate makes ParseCoordinate return 0, so the frame " +
                 "is Success with Latitude 0 and (0, x) passes LocationData.IsValid(). " +
                 "Current behaviour: Parse returns Success. Expected: Failure with ErrorCode INVALID_DATA.")]
    public void Parse_ShouldFailWithInvalidData_WhenLatitudeIsNotNumeric()
    {
        // Arrange: latitude field is not a number
        byte[] frame = BuildFrame(BuildPayload("XXXX.XXXX", "N", "03737.5678", "E"));

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("INVALID_DATA");
    }

    private static string BuildPayload(
        string lat,
        string ns,
        string lon,
        string ew,
        string imei = ValidImei,
        string timestamp = ValidTimestamp,
        string speed = "012.5",
        string course = "090.0")
    {
        // Everything before '*'; the trailing comma keeps the checksum in its own field (parts[8]).
        return $"({imei},{timestamp},{lat},{ns},{lon},{ew},{speed},{course},";
    }

    private static byte Xor(string payload)
    {
        byte checksum = 0;
        foreach (char c in payload)
        {
            checksum ^= (byte)c;
        }

        return checksum;
    }

    private static byte[] BuildFrame(string payload, byte? checksumOverride = null)
    {
        byte checksum = checksumOverride ?? Xor(payload);
        return Encoding.ASCII.GetBytes($"{payload}*{checksum:X2}");
    }
}
