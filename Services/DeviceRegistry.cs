#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace GpsTrackerProtocol.Services;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;

/// <summary>
/// In-memory registry of connected GPS devices, keyed by IMEI.
/// Tracks online/offline state, last-seen time, and connection metadata.
/// </summary>
/// <remarks>
/// <para>
/// State lives only in process memory. Nothing is persisted, so a restart empties the registry.
/// </para>
/// <para>
/// <b>Thread safety:</b> the backing store is a <see cref="ConcurrentDictionary{TKey,TValue}"/>.
/// Lookups, insertions and removals are safe to call from multiple threads. The
/// <see cref="Device"/> instances returned by this class are shared, mutable objects and are
/// not synchronized. <see cref="RegisterOrUpdate"/> and <see cref="MarkStaleDevicesOffline"/>
/// write fields without a lock, so a reader on another thread can see a mix of old and new
/// values. Concurrent <see cref="RegisterOrUpdate"/> calls for the same IMEI can also lose
/// <see cref="Device.ConnectionCount"/> increments.
/// </para>
/// </remarks>
public class DeviceRegistry
{
    private readonly ConcurrentDictionary<string, Device> _devices = new();
    private readonly ILogger<DeviceRegistry> _logger;

    /// <summary>
    /// Initializes a new, empty <see cref="DeviceRegistry"/>.
    /// </summary>
    /// <param name="logger">
    /// Logger for registration, offline and unregistration events. Null is not rejected here;
    /// the first logged event will throw a <see cref="NullReferenceException"/> instead.
    /// </param>
    public DeviceRegistry(ILogger<DeviceRegistry> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Registers a device when it connects, or refreshes its record if the IMEI is already known.
    /// This method also serves as the heartbeat: there is no separate heartbeat call, so a
    /// device signals liveness by calling this method again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>New IMEI:</b> creates a <see cref="Device"/> with a new GUID <c>Id</c>, <c>Status</c>
    /// <see cref="DeviceStatus.Online"/>, <c>IsActive</c> true, <c>RegistrationDate</c> and
    /// <c>LastSeen</c> set to <see cref="DateTime.UtcNow"/>, and <c>ConnectionCount</c> 1. An
    /// Information entry is logged.
    /// </para>
    /// <para>
    /// <b>Known IMEI:</b> sets <c>Status</c> to Online, sets <c>LastSeen</c> to
    /// <see cref="DateTime.UtcNow"/>, overwrites <c>IpAddress</c> with <paramref name="ipAddress"/>
    /// (including null), and increments <c>ConnectionCount</c>. <c>Protocol</c> and <c>Id</c> are
    /// not changed.
    /// </para>
    /// <para>
    /// <c>ConnectionCount</c> counts calls, not distinct TCP sessions. Each heartbeat increments it.
    /// </para>
    /// <para>
    /// <b>Thread safety:</b> safe to call concurrently for different IMEIs. For the same IMEI, the
    /// update step runs against the stored instance without a lock, so field writes may race and
    /// <c>ConnectionCount</c> may undercount.
    /// </para>
    /// </remarks>
    /// <param name="imei">The device IMEI (unique hardware identifier). Not validated.</param>
    /// <param name="protocol">
    /// The protocol the device speaks. Applied only when the device is first registered; ignored
    /// for known IMEIs.
    /// </param>
    /// <param name="ipAddress">Remote IP address of the device connection, or null if unknown.</param>
    /// <returns>
    /// The stored <see cref="Device"/> for <paramref name="imei"/>. Until <see cref="Unregister"/>
    /// removes it, every call for that IMEI returns the same instance.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="imei"/> is null.
    /// </exception>
    public Device RegisterOrUpdate(string imei, ProtocolType protocol, string? ipAddress = null)
    {
        var device = _devices.AddOrUpdate(
            imei,
            _ =>
            {
                _logger.LogInformation("New device registered: IMEI={Imei}, Protocol={Protocol}", imei, protocol);
                return new Device
                {
                    Id = Guid.NewGuid().ToString(),
                    Imei = imei,
                    Protocol = protocol,
                    Status = DeviceStatus.Online,
                    LastSeen = DateTime.UtcNow,
                    IpAddress = ipAddress,
                    IsActive = true,
                    RegistrationDate = DateTime.UtcNow,
                    ConnectionCount = 1
                };
            },
            (_, existing) =>
            {
                existing.Status = DeviceStatus.Online;
                existing.LastSeen = DateTime.UtcNow;
                existing.IpAddress = ipAddress;
                existing.ConnectionCount++;
                return existing;
            });

        return device;
    }

    /// <summary>
    /// Looks up a device by its IMEI.
    /// </summary>
    /// <remarks>
    /// The returned instance is live. Later updates made through <see cref="RegisterOrUpdate"/> or
    /// <see cref="MarkStaleDevicesOffline"/> are visible through it. It is a lock-free read and is
    /// safe to call concurrently.
    /// </remarks>
    /// <param name="imei">The IMEI to search for.</param>
    /// <returns>The device if registered, otherwise null.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="imei"/> is null.
    /// </exception>
    public Device? GetByImei(string imei)
    {
        _devices.TryGetValue(imei, out var device);
        return device;
    }

    /// <summary>
    /// Returns a snapshot of all registered devices, both online and offline.
    /// </summary>
    /// <remarks>
    /// The returned collection is a copy and does not change when devices are added or removed
    /// later. The <see cref="Device"/> objects in it are the live instances, so their properties
    /// keep changing. The copy is not atomic across the whole table: entries added or removed
    /// while it is being built may or may not appear. Safe to call concurrently.
    /// </remarks>
    /// <returns>A read-only list of the registered devices. Empty when none are registered.</returns>
    public IReadOnlyCollection<Device> GetAll() => _devices.Values.ToList().AsReadOnly();

    /// <summary>
    /// Marks online devices as offline when they have been silent for longer than
    /// <paramref name="timeout"/>. Devices are not removed. Intended to be called periodically from
    /// a background health-check timer.
    /// </summary>
    /// <remarks>
    /// A device is stale when it is <c>Online</c> and its <c>LastSeen</c> is earlier than
    /// <see cref="DateTime.UtcNow"/> minus <paramref name="timeout"/>. Devices already offline are
    /// skipped and not counted. Each transition is logged at Information.
    /// <para>
    /// <b>Thread safety:</b> the check and the write are not atomic. If
    /// <see cref="RegisterOrUpdate"/> sets a device online between this method's check and its
    /// write, this method can overwrite that status with Offline, leaving a device that just
    /// reconnected marked offline until its next heartbeat.
    /// </para>
    /// </remarks>
    /// <param name="timeout">
    /// Maximum allowed silence. Arguments are not validated. A negative value places the cutoff in
    /// the future, so every online device is marked offline.
    /// </param>
    /// <returns>The number of devices changed from online to offline by this call.</returns>
    public int MarkStaleDevicesOffline(TimeSpan timeout)
    {
        int count = 0;
        var cutoff = DateTime.UtcNow - timeout;

        foreach (var kvp in _devices)
        {
            if (kvp.Value.Status == DeviceStatus.Online && kvp.Value.LastSeen < cutoff)
            {
                kvp.Value.Status = DeviceStatus.Offline;
                count++;
                _logger.LogInformation("Device {Imei} marked offline (last seen {LastSeen})",
                    kvp.Key, kvp.Value.LastSeen);
            }
        }

        return count;
    }

    /// <summary>
    /// Removes a device from the registry entirely.
    /// </summary>
    /// <remarks>
    /// The removed instance is not modified. Callers that still hold a reference keep its last
    /// state. A later <see cref="RegisterOrUpdate"/> for the same IMEI creates a new
    /// <see cref="Device"/> with a new <c>Id</c> and <c>ConnectionCount</c> 1. The removal is
    /// atomic and safe to call concurrently. An Information entry is logged when a device is removed.
    /// </remarks>
    /// <param name="imei">The IMEI of the device to remove.</param>
    /// <returns>
    /// True if this call removed the device. False if it was not registered, including when another
    /// thread removed it first.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="imei"/> is null.
    /// </exception>
    public bool Unregister(string imei)
    {
        bool removed = _devices.TryRemove(imei, out _);
        if (removed)
            _logger.LogInformation("Device unregistered: IMEI={Imei}", imei);
        return removed;
    }
}
