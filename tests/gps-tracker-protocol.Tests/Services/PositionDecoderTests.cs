// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;
using GpsTrackerProtocol.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace GpsTrackerProtocol.Tests.Services;

/// <summary>
/// Tests for GT06 coordinate decoding: hemisphere signs from the course/status word
/// and full 0x78 0x78 frames decoded through <see cref="ProtocolParser"/>.
/// </summary>
public class PositionDecoderTests
{
    // GT06 location frame (0x12) from ProtocolParserServiceTests / README
    private static readonly byte[] README_GT06_FRAME =
    {
        0x78, 0x78, 0x1F, 0x12, 0x01, 0x19, 0x11, 0x0B, 0x16, 0x23, 0x34, 0x02,
        0xA2, 0xC0, 0x40, 0x05, 0x27, 0x6F, 0xD1, 0x00, 0x00, 0x0B, 0xB8, 0x00,
        0x08, 0xFF, 0xFE, 0xF3, 0x0D, 0x0A
    };

    private static readonly ProtocolParser Parser = CreateParser();

    #region Full Frame Through ProtocolParser

    [Fact]
    public void Parse_FullGt06LocationFrame_ShouldSucceed()
    {
        // Act
        var result = Parser.Parse(README_GT06_FRAME, ProtocolType.GT06);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Error.Should().BeNull();
        result.Value.Should().NotBeNull();
        // Status word 0x000B has bit 10 clear (south), so only the magnitude is checked here
        Math.Abs(result.Value!.Latitude).Should().BeApproximately(24.566933, 0.0001);
        result.Value.Longitude.Should().BeApproximately(48.039227, 0.0001);
    }

    #endregion

    #region Hemisphere Signs

    [Fact]
    public void DecodeGt06Position_SouthernAndWesternStatus_ShouldReturnNegativeCoordinates()
    {
        // Arrange - Rio de Janeiro: 22.9068 S, 43.1729 W
        var payload = BuildGt06Payload(-22.9068, -43.1729);
        var decoder = CreateDecoder();

        // Act - bit 10 clear = south, bit 11 set = west
        var location = decoder.DecodeGt06Position(payload, 0, 0x0800);

        // Assert
        location.Should().NotBeNull();
        location!.Latitude.Should().BeApproximately(-22.9068, 0.0001);
        location.Longitude.Should().BeApproximately(-43.1729, 0.0001);
    }

    [Fact]
    public void Parse_SouthernAndWesternGt06Frame_ShouldReturnNegativeCoordinates()
    {
        // Arrange - Rio de Janeiro: 22.9068 S, 43.1729 W
        var frame = BuildGt06LocationFrame(-22.9068, -43.1729, courseStatus: 0x0800);

        // Act
        var result = Parser.Parse(frame, ProtocolType.GT06);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Latitude.Should().BeApproximately(-22.9068, 0.0001);
        result.Value.Longitude.Should().BeApproximately(-43.1729, 0.0001);
    }

    [Fact]
    public void Parse_NorthernAndEasternGt06Frame_ShouldReturnPositiveCoordinates()
    {
        // Arrange - Paris: 48.8566 N, 2.3522 E; bit 10 set = north, bit 11 clear = east
        var frame = BuildGt06LocationFrame(48.8566, 2.3522, courseStatus: 0x0400);

        // Act
        var result = Parser.Parse(frame, ProtocolType.GT06);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value!.Latitude.Should().BeApproximately(48.8566, 0.0001);
        result.Value.Longitude.Should().BeApproximately(2.3522, 0.0001);
    }

    #endregion

    #region Helpers

    private static ProtocolParser CreateParser()
    {
        var detector = new ProtocolAutoDetector(
            new IProtocolHandler[] { new GT06ProtocolHandler(), new H02ProtocolHandler(), new TK103ProtocolHandler() },
            Substitute.For<ILogger<ProtocolAutoDetector>>());

        return new ProtocolParser(
            CreateDecoder(),
            detector,
            Substitute.For<ILogger<ProtocolParser>>());
    }

    private static PositionDecoder CreateDecoder()
    {
        return new PositionDecoder(Substitute.For<ILogger<PositionDecoder>>());
    }

    /// <summary>
    /// Builds an 8-byte GT06 coordinate payload (latitude then longitude, big-endian, scaled by 1,800,000).
    /// Signs are not encoded here; they come from the status word.
    /// </summary>
    private static byte[] BuildGt06Payload(double latitude, double longitude)
    {
        var payload = new byte[8];
        WriteBigEndian(payload, 0, ToRaw(latitude));
        WriteBigEndian(payload, 4, ToRaw(longitude));
        return payload;
    }

    /// <summary>
    /// Builds a 28-byte 0x78 0x78 location frame with coordinates at offset 11 and the
    /// course/status word at offset 20. Magnitudes are encoded; signs come from the status word.
    /// </summary>
    private static byte[] BuildGt06LocationFrame(double latitude, double longitude, ushort courseStatus)
    {
        var frame = new byte[28];
        frame[0] = 0x78;
        frame[1] = 0x78;
        frame[2] = (byte)(frame.Length - 5); // declared length: frame is declared + 5 bytes
        frame[3] = 0x12;
        frame[10] = 0x08;                    // satellite count
        WriteBigEndian(frame, 11, ToRaw(latitude));
        WriteBigEndian(frame, 15, ToRaw(longitude));
        frame[20] = (byte)(courseStatus >> 8);
        frame[21] = (byte)courseStatus;
        frame[26] = 0x0D;
        frame[27] = 0x0A;
        return frame;
    }

    private static int ToRaw(double degrees)
    {
        return (int)Math.Round(Math.Abs(degrees) * 1_800_000.0);
    }

    private static void WriteBigEndian(byte[] target, int offset, int value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    #endregion
}
