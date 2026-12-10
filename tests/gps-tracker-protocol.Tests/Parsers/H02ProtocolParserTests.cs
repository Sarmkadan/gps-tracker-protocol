#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// H02 Protocol Parser unit tests
// =====================================================================

namespace GpsTrackerProtocol.Tests.Parsers;

using System.Text;
using FluentAssertions;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Parsers;
using Xunit;

/// <summary>
/// Unit tests for H02ProtocolParser covering *HQ frames and $GPRMC sentences.
/// </summary>
public class H02ProtocolParserTests
{
    private readonly H02ProtocolParser _sut = new();

    [Fact]
    public void Parse_ShouldReturnLocation_WhenHqFrameHasValidFix()
    {
        // Arrange: *HQ,{IMEI},V1,{HHMMSS},A,{lat},{NS},{lon},{EW},{speed knots},{course},{DDMMYY},...#
        byte[] frame = Encoding.ASCII.GetBytes("*HQ,359710045123456,V1,081530,A,3723.2475,N,12158.3416,W,000.04,324.53,130323,FFFFFBFF#");

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        var location = result.Value!;
        location.DeviceId.Should().Be("359710045123456");
        location.Protocol.Should().Be(ProtocolType.H02);
        location.Latitude.Should().BeApproximately(37 + (23.2475 / 60), 0.00001);
        location.Longitude.Should().BeApproximately(-(121 + (58.3416 / 60)), 0.00001);
        location.Speed.Should().BeApproximately(0.04 * 1.852, 0.0001, "H02 speed is in knots and must be converted to km/h");
        location.Bearing.Should().BeApproximately(324.53, 0.0001);
        location.Timestamp.Should().Be(new DateTime(2023, 3, 13, 8, 15, 30, DateTimeKind.Utc));
    }

    [Fact]
    public void Parse_ShouldFail_WhenHqFrameValidityFlagIsV()
    {
        // Arrange: V = invalid fix
        byte[] frame = Encoding.ASCII.GetBytes("*HQ,359710045123456,V1,081530,V,3723.2475,N,12158.3416,W,000.00,000.00,130323,FFFFFBFF#");

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("INVALID_FIX");
    }

    [Fact]
    public void Parse_ShouldApplySouthAndWestSigns_WhenHemispheresAreSAndW()
    {
        // Arrange: southern and western hemisphere, both coordinates must be negative
        byte[] frame = Encoding.ASCII.GetBytes("*HQ,359710045123456,V1,081530,A,3345.1234,S,07012.5678,W,010.00,090.00,130323,FFFFFBFF#");

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeTrue();
        var location = result.Value!;
        location.Latitude.Should().BeApproximately(-(33 + (45.1234 / 60)), 0.00001);
        location.Longitude.Should().BeApproximately(-(70 + (12.5678 / 60)), 0.00001);
    }

    [Fact]
    public void Parse_ShouldKeepReceiveTime_WhenHqDateIsInvalid()
    {
        // Arrange: month 99 is not a valid date
        byte[] frame = Encoding.ASCII.GetBytes("*HQ,359710045123456,V1,081530,A,3723.2475,N,12158.3416,W,000.04,324.53,999999,FFFFFBFF#");
        var before = DateTime.UtcNow;

        // Act
        var result = _sut.Parse(frame);
        var after = DateTime.UtcNow;

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Timestamp.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    [Fact]
    public void Parse_ShouldFailWithChecksumError_WhenGprmcChecksumIsWrong()
    {
        // Arrange: correct checksum for this sentence is 60, frame carries 61
        byte[] frame = Encoding.ASCII.GetBytes("$GPRMC,010000.00,A,2824.237,N,08100.237,W,0.00,0.0,010100,0,E*61");

        // Act
        var result = _sut.Parse(frame);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Error?.ErrorCode.Should().Be("CHECKSUM_FAILED");
    }
}
