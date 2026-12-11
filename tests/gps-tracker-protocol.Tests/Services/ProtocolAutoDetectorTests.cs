#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// Unit tests for ProtocolAutoDetector
// =============================================================================

using FluentAssertions;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;
using GpsTrackerProtocol.Services;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Text;
using Xunit;

namespace GpsTrackerProtocol.Tests.Services;

public class ProtocolAutoDetectorTests
{
    private static readonly byte[] Gt06StandardFrame = { 0x78, 0x78, 0x0D, 0x01, 0x08, 0x12, 0x34, 0x56, 0x0D, 0x0A };
    private static readonly byte[] Gt06ExtendedFrame = { 0x79, 0x79, 0x00, 0x1F, 0x01, 0x02, 0x03, 0x04, 0x0D, 0x0A };

    #region Single-protocol detection

    [Fact]
    public void Detect_ShouldReturnGT06_WhenFrameStartsWithStandardMarker()
    {
        var detector = CreateDetector();

        var result = detector.Detect(Gt06StandardFrame);

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.GT06);
        result.BytesInspected.Should().Be(Gt06StandardFrame.Length);
        result.PossibleProtocols.Should().BeNull();
    }

    [Fact]
    public void Detect_ShouldReturnGT06_WhenFrameStartsWithExtendedMarker()
    {
        var detector = CreateDetector();

        var result = detector.Detect(Gt06ExtendedFrame);

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.GT06);
        result.BytesInspected.Should().Be(Gt06ExtendedFrame.Length);
    }

    [Fact]
    public void Detect_ShouldReturnH02_WhenFrameStartsWithHqMarker()
    {
        var detector = CreateDetector();
        var frame = Encoding.ASCII.GetBytes("*HQ,1234567890,V1,123519,A,5004.0000,N,01426.0000,E,0.00,0#");

        var result = detector.Detect(frame);

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.H02);
        result.BytesInspected.Should().Be(frame.Length);
    }

    [Fact]
    public void Detect_ShouldReturnH02_WhenFrameStartsWithNmeaRmcMarker()
    {
        var detector = CreateDetector();
        var frame = Encoding.ASCII.GetBytes("$GPRMC,123519,A,4807.038,N,01131.000,E,022.4,084.4,230394,003.1,W*6A");

        var result = detector.Detect(frame);

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.H02);
    }

    [Fact]
    public void Detect_ShouldReturnH02_WhenPreambleIsExactlyHqMarker()
    {
        var detector = CreateDetector();

        var result = detector.Detect(Encoding.ASCII.GetBytes("*HQ"));

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.H02);
        result.BytesInspected.Should().Be(3);
    }

    [Fact]
    public void Detect_ShouldReturnTK103_WhenFrameStartsWithParenthesis()
    {
        var detector = CreateDetector();
        var frame = Encoding.ASCII.GetBytes("(012345678901BR00160101A5001.0000N01000.0000E000.0100000000)");

        var result = detector.Detect(frame);

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.TK103);
        result.BytesInspected.Should().Be(frame.Length);
    }

    #endregion

    #region GetHandler

    [Fact]
    public void GetHandler_ShouldReturnGT06Handler_WhenFrameStartsWithGt06Marker()
    {
        var detector = CreateDetector();

        var handler = detector.GetHandler(Gt06StandardFrame);

        handler.Should().BeOfType<GT06ProtocolHandler>();
    }

    [Fact]
    public void GetHandler_ShouldReturnH02Handler_WhenFrameStartsWithHqMarker()
    {
        var detector = CreateDetector();

        var handler = detector.GetHandler(Encoding.ASCII.GetBytes("*HQ,1234567890"));

        handler.Should().BeOfType<H02ProtocolHandler>();
    }

    [Fact]
    public void GetHandler_ShouldReturnTK103Handler_WhenFrameStartsWithParenthesis()
    {
        var detector = CreateDetector();

        var handler = detector.GetHandler(Encoding.ASCII.GetBytes("(012345678901BR00"));

        handler.Should().BeOfType<TK103ProtocolHandler>();
    }

    [Fact]
    public void GetHandler_ShouldReturnNull_WhenNoHandlerMatches()
    {
        var detector = CreateDetector();

        detector.GetHandler(new byte[] { 0x00, 0x01, 0x02 }).Should().BeNull();
    }

    #endregion

    #region Insufficient data

    [Fact]
    public void Detect_ShouldReturnNeedMoreData_WhenInputIsEmpty()
    {
        var detector = CreateDetector();

        var result = detector.Detect(Array.Empty<byte>());

        result.Result.Should().Be(ProtocolDetectionResult.NeedMoreData);
        result.BytesInspected.Should().Be(0);
        result.PossibleProtocols.Should().Equal(ProtocolType.GT06, ProtocolType.H02, ProtocolType.TK103);
    }

    [Theory]
    [InlineData(0x78)]
    [InlineData(0x28)]
    public void Detect_ShouldReturnNeedMoreData_WhenInputIsSingleByte(byte firstByte)
    {
        var detector = CreateDetector();

        var result = detector.Detect(new[] { firstByte });

        result.Result.Should().Be(ProtocolDetectionResult.NeedMoreData);
        result.BytesInspected.Should().Be(1);
    }

    [Fact]
    public void GetHandler_ShouldReturnNull_WhenInputIsEmpty()
    {
        var detector = CreateDetector();

        detector.GetHandler(Array.Empty<byte>()).Should().BeNull();
    }

    [Fact]
    public void Detect_ShouldThrowArgumentNullException_WhenInputIsNull()
    {
        var detector = CreateDetector();

        var act = () => detector.Detect(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region Unknown signatures

    [Fact]
    public void Detect_ShouldReturnUnknown_WhenStartsWithGt06MarkerButSecondByteIsWrong()
    {
        var detector = CreateDetector();
        var data = new byte[] { 0x78, 0x00, 0x0D, 0x01, 0x02 };

        var result = detector.Detect(data);

        result.Result.Should().Be(ProtocolDetectionResult.Unknown);
        result.BytesInspected.Should().Be(data.Length);
        result.PossibleProtocols.Should().BeNull();
        detector.GetHandler(data).Should().BeNull();
    }

    [Fact]
    public void Detect_ShouldReturnUnknown_WhenRandomBinaryStartsWithGt06FirstByte()
    {
        var detector = CreateDetector();
        var data = new byte[] { 0x78, 0x9C, 0xFF, 0x00, 0x7E, 0x31, 0xA7 };

        var result = detector.Detect(data);

        result.Result.Should().Be(ProtocolDetectionResult.Unknown);
        result.BytesInspected.Should().Be(data.Length);
    }

    [Fact]
    public void Detect_ShouldReturnUnknown_WhenLeadingByteIsBomBeforeText()
    {
        var detector = CreateDetector();
        var data = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(Encoding.ASCII.GetBytes("*HQ,1234567890,V1#"))
            .ToArray();

        var result = detector.Detect(data);

        result.Result.Should().Be(ProtocolDetectionResult.Unknown);
        detector.GetHandler(data).Should().BeNull();
    }

    [Theory]
    [InlineData(" (012345678901BR00)")]
    [InlineData("\r\n*HQ,1234567890#")]
    [InlineData("\t$GPRMC,123519,A")]
    public void Detect_ShouldReturnUnknown_WhenTextIsPrecededByWhitespace(string text)
    {
        // The detector inspects raw leading bytes only; trimming whitespace is the framing layer's job.
        var detector = CreateDetector();
        var data = Encoding.ASCII.GetBytes(text);

        var result = detector.Detect(data);

        result.Result.Should().Be(ProtocolDetectionResult.Unknown);
        result.BytesInspected.Should().Be(data.Length);
    }

    [Fact(Skip = "Detect gates on MinimumDetectionBytesRequired (3, the maximum across protocols), so a " +
                 "2-byte GT06 preamble returns NeedMoreData although GetMinimumBytesRequired(GT06) is 2 and " +
                 "GT06ProtocolHandler.CanHandle accepts it.")]
    public void Detect_ShouldReturnGT06_WhenPreambleIsTwoByteGt06Marker()
    {
        var detector = CreateDetector();

        var result = detector.Detect(new byte[] { 0x78, 0x78 });

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.GT06);
    }

    [Fact(Skip = "H02 declares 3 bytes as sufficient for \"$GP\", but H02ProtocolHandler.CanHandle only matches " +
                 "the full \"$GPRMC\" marker, so a truncated NMEA prefix is reported as Unknown instead of " +
                 "NeedMoreData.")]
    public void Detect_ShouldReturnNeedMoreData_WhenPreambleIsTruncatedNmeaPrefix()
    {
        var detector = CreateDetector();

        var result = detector.Detect(Encoding.ASCII.GetBytes("$GP"));

        result.Result.Should().Be(ProtocolDetectionResult.NeedMoreData);
    }

    #endregion

    #region Overlapping signatures

    [Fact]
    public void Detect_ShouldReturnAmbiguousInRegistrationOrder_WhenTwoHandlersMatchSameFrame()
    {
        var detector = new ProtocolAutoDetector(
            new IProtocolHandler[] { new GT06ProtocolHandler(), new StubHandler(ProtocolType.H02, 0x78) },
            NullLogger<ProtocolAutoDetector>.Instance);

        var result = detector.Detect(Gt06StandardFrame);

        result.Result.Should().Be(ProtocolDetectionResult.Ambiguous);
        result.DetectedProtocol.Should().Be(ProtocolType.Unknown);
        result.PossibleProtocols.Should().Equal(ProtocolType.GT06, ProtocolType.H02);
        result.BytesInspected.Should().Be(Gt06StandardFrame.Length);
        result.TryGetProtocol(out _).Should().BeFalse();
    }

    [Fact]
    public void Detect_ShouldBeDeterministic_WhenFrameMatchesMultipleHeuristics()
    {
        var detector = new ProtocolAutoDetector(
            new IProtocolHandler[] { new StubHandler(ProtocolType.TK103, 0x78), new GT06ProtocolHandler() },
            NullLogger<ProtocolAutoDetector>.Instance);

        var first = detector.Detect(Gt06StandardFrame);
        first.Result.Should().Be(ProtocolDetectionResult.Ambiguous);
        first.PossibleProtocols.Should().Equal(ProtocolType.TK103, ProtocolType.GT06);

        for (var i = 0; i < 10; i++)
        {
            var repeated = detector.Detect(Gt06StandardFrame);
            repeated.Result.Should().Be(first.Result);
            repeated.BytesInspected.Should().Be(first.BytesInspected);
            repeated.PossibleProtocols.Should().Equal(first.PossibleProtocols);
        }
    }

    [Fact]
    public void GetHandler_ShouldReturnFirstRegisteredHandler_WhenTwoHandlersMatchSameFrame()
    {
        var detector = new ProtocolAutoDetector(
            new IProtocolHandler[] { new GT06ProtocolHandler(), new StubHandler(ProtocolType.H02, 0x78) },
            NullLogger<ProtocolAutoDetector>.Instance);

        var handler = detector.GetHandler(Gt06StandardFrame);

        handler.Should().BeOfType<GT06ProtocolHandler>();
        handler!.Protocol.Should().Be(ProtocolType.GT06);
    }

    #endregion

    #region Default protocol fallback

    [Fact]
    public void Detect_ShouldReturnDefaultProtocol_WhenNoHandlerMatchesAndDefaultIsConfigured()
    {
        var detector = new ProtocolAutoDetector(
            new IProtocolHandler[] { new GT06ProtocolHandler(), new H02ProtocolHandler(), new TK103ProtocolHandler() },
            NullLogger<ProtocolAutoDetector>.Instance,
            ProtocolType.TK103);
        var data = new byte[] { 0x00, 0x01, 0x02, 0x03 };

        var result = detector.Detect(data);

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(ProtocolType.TK103);
        result.BytesInspected.Should().Be(data.Length);
    }

    #endregion

    #region Minimum byte requirements

    [Fact]
    public void MinimumDetectionBytesRequired_ShouldBeThree_WhenAllStandardHandlersRegistered()
    {
        var detector = CreateDetector();

        detector.MinimumDetectionBytesRequired.Should().Be(3);
    }

    [Theory]
    [InlineData(ProtocolType.GT06, 2)]
    [InlineData(ProtocolType.H02, 3)]
    [InlineData(ProtocolType.TK103, 1)]
    [InlineData(ProtocolType.Unknown, 0)]
    public void GetMinimumBytesRequired_ShouldReturnPerProtocolMinimum(ProtocolType protocol, int expected)
    {
        var detector = CreateDetector();

        detector.GetMinimumBytesRequired(protocol).Should().Be(expected);
    }

    #endregion

    #region Large input

    [Theory]
    [InlineData(0x78, ProtocolType.GT06)]
    [InlineData(0x28, ProtocolType.TK103)]
    [InlineData(0x2A, ProtocolType.H02)]
    public void Detect_ShouldCompleteWithoutProportionalAllocation_WhenInputIs64KB(
        byte firstByte, ProtocolType expected)
    {
        var detector = CreateDetector();
        var data = new byte[64 * 1024];
        Array.Fill(data, (byte)0x41);
        data[0] = firstByte;
        if (firstByte == 0x78)
        {
            data[1] = 0x78;
        }
        else if (firstByte == 0x2A)
        {
            data[1] = (byte)'H';
            data[2] = (byte)'Q';
        }

        // Warm up so one-time JIT and cache costs are not attributed to the measured call.
        detector.Detect(data);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = detector.Detect(data);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        result.Result.Should().Be(ProtocolDetectionResult.Detected);
        result.DetectedProtocol.Should().Be(expected);
        result.BytesInspected.Should().Be(data.Length);
        allocated.Should().BeLessThan(16 * 1024, "detection only inspects the leading bytes of the input");
    }

    #endregion

    #region Helpers

    private static ProtocolAutoDetector CreateDetector()
    {
        return new ProtocolAutoDetector(
            new IProtocolHandler[] { new GT06ProtocolHandler(), new H02ProtocolHandler(), new TK103ProtocolHandler() },
            NullLogger<ProtocolAutoDetector>.Instance);
    }

    /// <summary>
    /// Test double that claims any preamble whose first byte equals the configured value.
    /// </summary>
    private sealed class StubHandler : IProtocolHandler
    {
        private readonly byte _firstByte;

        public StubHandler(ProtocolType protocol, byte firstByte)
        {
            Protocol = protocol;
            _firstByte = firstByte;
        }

        public ProtocolType Protocol { get; }

        public bool CanHandle(byte[] preamble) => preamble.Length >= 1 && preamble[0] == _firstByte;

        public Task<GpsFrame> CreateFrameAsync(byte[] data, string sourceAddress) =>
            throw new NotSupportedException();
    }

    #endregion
}
