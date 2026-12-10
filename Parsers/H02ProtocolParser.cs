#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// H02 protocol parser implementation
// =====================================================================

namespace GpsTrackerProtocol.Parsers;

using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;
using GpsTrackerProtocol.Utilities;
using GpsTrackerProtocol;

/// <summary>
/// Parser for H02 protocol frames (NMEA and proprietary formats).
/// </summary>
public class H02ProtocolParser : IFrameParser<LocationData>, IProtocolParser
{
    /// <inheritdoc/>
    public ProtocolType ProtocolType => ProtocolType.H02;

    /// <inheritdoc/>
    public string ParserName => "H02 Protocol Parser";

    /// <inheritdoc/>
    public ParseResult<LocationData> Parse(ReadOnlySpan<byte> frameData)
    {
        if (frameData.IsEmpty)
        {
            return ParseResult<LocationData>.Failure(
                "EMPTY_FRAME",
                "H02 frame is empty",
                0,
                ProtocolType.H02
            );
        }

        try
        {
            // Validate minimum frame size before any parsing
            if (frameData.Length < ProtocolConstants.H02_MIN_FRAME_SIZE)
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_FRAME",
                    $"H02 frame too short: expected at least {ProtocolConstants.H02_MIN_FRAME_SIZE} bytes, got {frameData.Length} bytes",
                    0,
                    ProtocolType.H02
                );
            }

            // Validate maximum frame size to prevent allocation attacks
            if (frameData.Length > ProtocolConstants.H02_MAX_FRAME_SIZE)
            {
                return ParseResult<LocationData>.Failure(
                    "INVALID_FRAME",
                    $"H02 frame too large: maximum {ProtocolConstants.H02_MAX_FRAME_SIZE} bytes, got {frameData.Length} bytes",
                    0,
                    ProtocolType.H02
                );
            }


            // Validate checksum BEFORE parsing any data
            if (!ValidateChecksum(frameData))
            {
                return ParseResult<LocationData>.Failure(
                    "CHECKSUM_FAILED",
                    "H02 checksum validation failed",
                    frameData.Length - 3,
                    ProtocolType.H02
                );
            }

            // Convert to string for parsing
            string frameStr = System.Text.Encoding.ASCII.GetString(frameData);
            var parts = frameStr.Split(',');

            var location = new LocationData
            {
                DeviceId = ExtractDeviceId(frameStr),
                Protocol = ProtocolType.H02,
                Timestamp = DateTime.UtcNow // Will be updated with extracted timestamp
            };

            if (frameStr.StartsWith(ProtocolConstants.H02_HQ_START_MARKER))
            {
                // *HQ,{IMEI},V1,{HHMMSS},[{A|V},]{lat},{NS},{lon},{EW},{speed_knots},{bearing},{DDMMYY},...#
                // The validity flag is optional; a 'V' flag means the fix is invalid.
                string hqBody = frameStr.TrimEnd().TrimEnd('#');
                var hqParts = hqBody.Split(',');
                int shift = hqParts.Length > 4 && (hqParts[4] == "A" || hqParts[4] == "V") ? 1 : 0;

                if (shift == 1 && hqParts[4] == "V")
                {
                    return ParseResult<LocationData>.Failure(
                        "INVALID_FIX",
                        "H02 frame reports no valid GPS fix (validity flag V)",
                        0,
                        ProtocolType.H02
                    );
                }

                if (hqParts.Length >= 10 + shift)
                {
                    // Parse timestamp: DDMMYY + HHMMSS; keep receive time if the date is unparseable
                    int dateIndex = 10 + shift;
                    if (hqParts.Length > dateIndex && hqParts[dateIndex].Length >= 6 && hqParts[3].Length >= 6)
                    {
                        string datePart = hqParts[dateIndex][..6];
                        string timePart = hqParts[3][..6];
                        if (DateTime.TryParseExact(datePart + timePart, "ddMMyyHHmmss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var timestamp))
                        {
                            location.Timestamp = timestamp;
                        }
                    }

                    location.Latitude = ParseCoordinate(hqParts[4 + shift], hqParts[5 + shift]);
                    // Use the E/W indicator, not the longitude value that precedes it.
                    location.Longitude = ParseCoordinate(hqParts[6 + shift], hqParts[7 + shift]);
                    // H02 reports speed in knots; LocationData.Speed is km/h.
                    location.Speed = GpsUtilities.KnotsToKmh(double.Parse(hqParts[8 + shift], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture));
                    location.Bearing = double.Parse(hqParts[9 + shift], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            else if (parts.Length >= 9)
            {
                // $GPRMC,{HHMMSS.ss},{A/V},{lat},{NS},{lon},{EW},{speed},{bearing},{DDMMYY},...
                var timeStr = parts[1].Length >= 6 ? parts[1][..6] : parts[1];
                if (parts.Length > 9 && parts[9].Length >= 6)
                {
                    string datePart = parts[9][..6];
                    if (DateTime.TryParseExact(datePart + timeStr, "ddMMyyHHmmss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var timestamp))
                    {
                        location.Timestamp = timestamp;
                    }
                }

                location.Latitude = ParseCoordinate(parts[3], parts[4]);
                location.Longitude = ParseCoordinate(parts[5], parts[6]);
                location.Speed = double.Parse(parts[7], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
                location.Bearing = double.Parse(parts[8], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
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
                    ProtocolType.H02
                );
            }

            return ParseResult<LocationData>.Success(location);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException
            or IndexOutOfRangeException or InvalidOperationException or GpsTrackerException)
        {
            return ParseResult<LocationData>.Failure(
                "PARSE_ERROR",
                $"H02 parsing failed: {ex.Message}",
                0,
                ProtocolType.H02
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
            if (frameData.Length < ProtocolConstants.H02_MIN_FRAME_SIZE)
                return false;

            if (frameData.Length > ProtocolConstants.H02_MAX_FRAME_SIZE)
                return false;

            // Check if it looks like H02 format (starts with $ or *HQ)
            string frameStr = System.Text.Encoding.ASCII.GetString(frameData);
            if (!frameStr.StartsWith("$") && !frameStr.StartsWith("*HQ"))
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
        string frameStr = System.Text.Encoding.ASCII.GetString(frameData).Trim();

        // *HQ frames carry no XOR checksum; only '$' sentences are checked.
        if (frameStr.StartsWith(ProtocolConstants.H02_HQ_START_MARKER))
        {
            return true;
        }

        // H02 protocol is typically NMEA-like with a checksum after '*'
        int startDelimiterIndex = frameStr.IndexOf('$');
        int checksumDelimiterIndex = frameStr.IndexOf('*');

        if (startDelimiterIndex == -1 || checksumDelimiterIndex == -1 || checksumDelimiterIndex < startDelimiterIndex)
        {
            // Invalid H02 frame format or no checksum present
            return false;
        }

        // Extract the data part for checksum calculation (between '$' and '*')
        string dataForChecksum = frameStr.Substring(startDelimiterIndex + 1, checksumDelimiterIndex - startDelimiterIndex - 1);
        byte calculatedChecksum = 0;
        foreach (char c in dataForChecksum)
        {
            calculatedChecksum ^= (byte)c;
        }

        // Extract the provided checksum (two hex digits after '*')
        if (checksumDelimiterIndex + 3 > frameStr.Length)
        {
            // Checksum part is too short
            return false;
        }
        string providedChecksumHex = frameStr.Substring(checksumDelimiterIndex + 1, 2);

        if (!byte.TryParse(providedChecksumHex, System.Globalization.NumberStyles.HexNumber, null, out byte providedChecksum))
        {
            // Invalid hexadecimal checksum string
            return false;
        }

        return calculatedChecksum == providedChecksum;
    }

    private string ExtractDeviceId(string frameStr)
    {
        if (frameStr.StartsWith(ProtocolConstants.H02_HQ_START_MARKER))
        {
            // *HQ,{IMEI},V1,...
            var parts = frameStr.Split(',');
            return parts.Length > 1 ? parts[1] : "unknown";
        }
        else
        {
            // $GPRMC,... - device ID is typically the first field after header
            var parts = frameStr.Split(',');
            return parts.Length > 0 ? parts[0] : "unknown";
        }
    }

    private double ParseCoordinate(string value, string direction)
    {
        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var coord))
            return 0;

        var degrees = Math.Floor(coord / 100);
        var minutes = coord - (degrees * 100);
        var coordinate = degrees + (minutes / 60);

        if (direction == "S" || direction == "W")
            coordinate = -coordinate;

        return coordinate;
    }
}
