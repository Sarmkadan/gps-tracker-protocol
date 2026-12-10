#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// GT06 protocol parser implementation
// =====================================================================

namespace GpsTrackerProtocol.Parsers;

using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;
using GpsTrackerProtocol;

/// <summary>
/// Parser for GT06 protocol frames.
/// </summary>
public class Gt06ProtocolParser : IFrameParser<LocationData>, IProtocolParser
{
    /// <inheritdoc/>
    public ProtocolType ProtocolType => ProtocolType.GT06;

    /// <inheritdoc/>
    public string ParserName => "GT06 Protocol Parser";

    /// <inheritdoc/>
    public ParseResult<LocationData> Parse(ReadOnlySpan<byte> frameData)
    {
        if (frameData.IsEmpty)
        {
            return ParseResult<LocationData>.Failure(
                "EMPTY_FRAME",
                "GT06 frame is empty",
                0,
                ProtocolType.GT06
            );
        }

        try
        {
            // Validate minimum frame size before any access
            if (frameData.Length < ProtocolConstants.GT06_MIN_FRAME_SIZE)
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_FRAME",
                    $"GT06 frame too short: expected at least {ProtocolConstants.GT06_MIN_FRAME_SIZE} bytes, got {frameData.Length} bytes",
                    0,
                    ProtocolType.GT06
                );
            }

            // Validate maximum frame size to prevent allocation attacks
            if (frameData.Length > ProtocolConstants.GT06_MAX_FRAME_SIZE)
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_FRAME",
                    $"GT06 frame too large: maximum {ProtocolConstants.GT06_MAX_FRAME_SIZE} bytes, got {frameData.Length} bytes",
                    0,
                    ProtocolType.GT06
                );
            }

            // Validate start markers
            if (frameData[0] != ProtocolConstants.GT06_START_MARKER && frameData[0] != ProtocolConstants.GT06_EXTENDED_START_MARKER)
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_START_MARKER",
                    $"GT06 invalid start marker: expected 0x78 or 0x79, got 0x{frameData[0]:X2}",
                    0,
                    ProtocolType.GT06
                );
            }

            // Validate stop markers (last two bytes must be 0x0D 0x0A)
            if (frameData[^2] != ProtocolConstants.GT06_END_MARKER || frameData[^1] != 0x0A)
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_STOP_MARKERS",
                    "GT06 invalid stop markers: expected 0x0D 0x0A at end of frame",
                    frameData.Length - 2,
                    ProtocolType.GT06
                );
            }

            // Validate checksum
            if (!ValidateChecksum(frameData))
            {
                return ParseResult<LocationData>.Failure(
                    "CHECKSUM_FAILED",
                    "GT06 checksum validation failed",
                    frameData.Length - 3,
                    ProtocolType.GT06
                );
            }

            // Extract declared length from frame (byte at index 2)
            byte declaredLength = frameData[2];

            // Validate that declared length is reasonable (prevent allocation attacks)
            if (declaredLength > ProtocolConstants.GT06_MAX_FRAME_SIZE - 7)
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_LENGTH",
                    $"GT06 declared length too large: {declaredLength} bytes",
                    2,
                    ProtocolType.GT06
                );
            }

            // Validate declared length against actual buffer size
            int minimumRequiredLength = declaredLength + 5;
            if (frameData.Length < minimumRequiredLength)
            {
                return ParseResult<LocationData>.Failure(
                    "LENGTH_MISMATCH",
                    $"GT06 declared length mismatch: declared {declaredLength} bytes of data, but frame has {frameData.Length} bytes total. Minimum required: {minimumRequiredLength} bytes",
                    2,
                    ProtocolType.GT06
                );
            }

            var location = new LocationData
            {
                // The 0x12 location packet carries no device ID; the device is bound to the connection at login
                DeviceId = "unknown",
                Protocol = ProtocolType.GT06,
                Timestamp = DateTime.UtcNow // Will be updated with extracted timestamp
            };

            // Extract GPS data from specific byte positions with bounds checking.
            // Layout: datetime 4-9, GPS info 10, latitude 11-14, longitude 15-18,
            // speed 19 (1 byte), course/status 20-21 (16 bits, big-endian).
            if (frameData.Length >= 30)
            {
                if (!TryExtractTimestamp(frameData, 4, out DateTime timestamp))
                {
                    return ParseResult<LocationData>.Failure(
                        "INVALID_TIMESTAMP",
                        "GT06 timestamp is not a valid date and time",
                        4,
                        ProtocolType.GT06
                    );
                }

                location.Timestamp = timestamp;
                ushort courseStatus = (ushort)((frameData[20] << 8) | frameData[21]);
                location.Latitude = ExtractCoordinate(frameData, 11, true, courseStatus);
                location.Longitude = ExtractCoordinate(frameData, 15, false, courseStatus);
                location.Speed = ExtractSpeed(frameData, 19);
                location.Bearing = courseStatus & 0x03FF;
                location.SatelliteCount = frameData[23];
            }
            else
            {
                // Use current time if we can't extract timestamp from frame
                location.Timestamp = DateTime.UtcNow;
            }

            if (!location.IsValid())
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_DATA",
                    "Location data validation failed: invalid coordinates or required fields",
                    0,
                    ProtocolType.GT06
                );
            }

            return ParseResult<LocationData>.Success(location);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException
            or IndexOutOfRangeException or InvalidOperationException or GpsTrackerException)
        {
            return ParseResult<LocationData>.Failure(
                "PARSE_ERROR",
                $"GT06 parsing failed: {ex.Message}",
                0,
                ProtocolType.GT06
            );
        }
    }

    /// <inheritdoc/>
    public bool TryParse(ReadOnlySpan<byte> frameData, out LocationData? result)
    {
        var parseResult = Parse(frameData);
        result = parseResult.IsSuccess ? parseResult.Value : null;
        return parseResult.IsSuccess;
    }

    /// <inheritdoc/>
    public ParseResult<LocationData> Parse(GpsFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Parse(frame.RawData.AsSpan());
    }


    /// <inheritdoc/>
    public bool Validate(ReadOnlySpan<byte> frameData)
    {
        try
        {
            if (frameData.Length < ProtocolConstants.GT06_MIN_FRAME_SIZE)
                return false;

            if (frameData.Length > ProtocolConstants.GT06_MAX_FRAME_SIZE)
                return false;

            if (frameData[0] != ProtocolConstants.GT06_START_MARKER && frameData[0] != ProtocolConstants.GT06_EXTENDED_START_MARKER)
                return false;

            if (frameData[^2] != ProtocolConstants.GT06_END_MARKER || frameData[^1] != 0x0A)
                return false;

            return ValidateChecksum(frameData);
        }
        catch
        {
            return false;
        }
    }

    private bool ValidateChecksum(ReadOnlySpan<byte> frameData)
    {
        // A valid GT06 frame must have at least 7 bytes:
        // 2 Start + 1 Packet Length + 1 Protocol Number + 1 Information Content (min) + 1 Checksum + 2 Stop.
        if (frameData.Length < 7)
        {
            return false;
        }

        // The checksum byte is located at frameData[frameData.Length - 3].
        // The stop bytes are at frameData[frameData.Length - 2] and frameData[frameData.Length - 1].
        byte expectedChecksum = frameData[frameData.Length - 3];

        // Calculate XOR sum from frameData[2] (Packet Length) up to frameData[frameData.Length - 4]
        byte calculatedChecksum = 0;
        for (int i = 2; i <= frameData.Length - 4; i++)
        {
            calculatedChecksum ^= frameData[i];
        }

        return calculatedChecksum == expectedChecksum;
    }

    private bool TryExtractTimestamp(ReadOnlySpan<byte> frameData, int offset, out DateTime timestamp)
    {
        // GT06 timestamp format: year (years since 2000), month, day, hour, minute, second
        int year = 2000 + frameData[offset];
        int month = frameData[offset + 1];
        int day = frameData[offset + 2];
        int hour = frameData[offset + 3];
        int minute = frameData[offset + 4];
        int second = frameData[offset + 5];

        if (month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour > 23 || minute > 59 || second > 59)
        {
            timestamp = default;
            return false;
        }

        timestamp = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);
        return true;
    }

    private double ExtractCoordinate(ReadOnlySpan<byte> frameData, int offset, bool isLatitude, ushort courseStatus)
    {
        // GT06 coordinates are stored as 4-byte unsigned integers representing 1/1800000 degrees (30000 * 60)
        uint raw = (uint)((frameData[offset] << 24) | (frameData[offset + 1] << 16) | (frameData[offset + 2] << 8) | frameData[offset + 3]);
        double degrees = raw / 1_800_000.0;

        if (isLatitude)
        {
            // Bit 10 of course/status: latitude hemisphere (1: North, 0: South)
            bool isNorth = (courseStatus & 0x0400) != 0;
            if (!isNorth)
                degrees = -degrees;
        }
        else
        {
            // Bit 11 of course/status: longitude hemisphere (1: West, 0: East)
            bool isWest = (courseStatus & 0x0800) != 0;
            if (isWest)
                degrees = -degrees;
        }

        return degrees;
    }

    private double ExtractSpeed(ReadOnlySpan<byte> frameData, int offset)
    {
        // Speed is a 1-byte unsigned integer in km/h
        return frameData[offset];
    }
}
