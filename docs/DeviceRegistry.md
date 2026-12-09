# DeviceRegistry

`DeviceRegistry` (`Services/DeviceRegistry.cs`) is the in-memory table of GPS devices, keyed by IMEI. It records each device's online/offline status and last-seen time. It has no separate connect, heartbeat or disconnect methods: those steps are performed by `RegisterOrUpdate`, `MarkStaleDevicesOffline` and `Unregister`.

State is held only in process memory. A restart empties the registry.

## Lifecycle

| Stage | Trigger | Method | Effect on the `Device` |
|-------|---------|--------|------------------------|
| Connect / register | First frame from an unknown IMEI | `RegisterOrUpdate` | New `Device`: new GUID `Id`, `Status` Online, `ConnectionCount` 1 |
| Heartbeat | Any later call for a known IMEI | `RegisterOrUpdate` | `Status` Online, `LastSeen` = now, `IpAddress` overwritten, `ConnectionCount` +1 |
| Timeout | Periodic health check | `MarkStaleDevicesOffline(timeout)` | Online devices with `LastSeen` older than `now - timeout` become Offline. The device stays in the registry. |
| Disconnect | Connection closed and removed by the caller | `Unregister` | Device removed. Its next `RegisterOrUpdate` creates a new `Device` with a new `Id`. |

Points to keep in mind:

- **Heartbeat is not a separate call.** Each call to `RegisterOrUpdate` counts as a heartbeat, so `ConnectionCount` counts calls, not TCP sessions.
- **Timeout does not remove devices.** Offline devices remain in the registry until `Unregister` is called.
- **`Protocol` is set only on first registration.** Later calls with a different protocol leave it unchanged.

## Sequence

```mermaid
sequenceDiagram
    autonumber
    participant Dev as GPS device
    participant Srv as Connection handler
    participant Reg as DeviceRegistry
    participant Health as Health-check timer

    Dev->>Srv: Connect and send first frame (IMEI)
    Srv->>Reg: RegisterOrUpdate(imei, protocol, ip)
    Reg-->>Srv: Device (Status = Online, ConnectionCount = 1)

    loop Each frame or heartbeat
        Dev->>Srv: Frame / heartbeat
        Srv->>Reg: RegisterOrUpdate(imei, protocol, ip)
        Reg-->>Srv: Device (LastSeen = now, ConnectionCount + 1)
    end

    loop Every health-check interval
        Health->>Reg: MarkStaleDevicesOffline(timeout)
        Note over Reg: Online and LastSeen < now - timeout → Offline
        Reg-->>Health: count of devices marked offline
    end

    Dev--xSrv: Connection closed
    Srv->>Reg: Unregister(imei)
    Reg-->>Srv: true (removed)
```

## Thread safety

- The table is a `ConcurrentDictionary`. Lookups, inserts and removals are safe from multiple threads.
- `Device` objects are shared and mutable, and they are not locked. A reader on another thread can see a mix of old and new fields.
- Concurrent `RegisterOrUpdate` calls for the same IMEI can lose `ConnectionCount` increments.
- `MarkStaleDevicesOffline` checks and writes `Status` without a lock. If a device reconnects between the check and the write, it can be left marked Offline until its next heartbeat.

## Exceptions

- `RegisterOrUpdate`, `GetByImei` and `Unregister` throw `ArgumentNullException` when `imei` is null.
- `MarkStaleDevicesOffline` does not validate `timeout`. A negative value marks every online device offline.
- A null `logger` passed to the constructor is not rejected. The first logged event throws `NullReferenceException`.
