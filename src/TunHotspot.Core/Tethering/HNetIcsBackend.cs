using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.Tethering;

public sealed class HNetIcsBackend : IIcsSharingBackend
{
    private const string NetworkConnectionsShellNamespace = "shell:::{7007ACC7-3202-11D1-AAD2-00805FC1270E}";
    private const string NetworkClassRegistryPath = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    internal const int SharingTypePublic = 0;
    internal const int SharingTypePrivate = 1;

    private readonly Func<bool> _elevationChecker;

    public bool IsElevated => _elevationChecker();

    public HNetIcsBackend(Func<bool>? elevationChecker = null)
    {
        _elevationChecker = elevationChecker ?? CheckWindowsAdministrator;
    }

    public IcsVisibilityProbe ProbeVisibility(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        if (adapters is null)
        {
            throw new ArgumentNullException(nameof(adapters));
        }

        var hnetResult = TryProbeViaHNetCfg();
        if (hnetResult.Success)
        {
            return new IcsVisibilityProbe
            {
                Available = true,
                Source = IcsProbeSource.HNetCfg,
                VisibleAdapterGuids = hnetResult.VisibleGuids,
                Connections = hnetResult.Connections
            };
        }

        var shellResult = TryProbeViaShellConnectionsFolder(adapters);
        if (shellResult.Success)
        {
            return new IcsVisibilityProbe
            {
                Available = true,
                Source = IcsProbeSource.ShellConnectionsFolder,
                VisibleAdapterGuids = shellResult.VisibleGuids,
                Connections = shellResult.Connections,
                HNetError = hnetResult.Error
            };
        }

        return new IcsVisibilityProbe
        {
            Available = false,
            Source = IcsProbeSource.None,
            HNetError = hnetResult.Error,
            Error = shellResult.Error ?? hnetResult.Error
        };
    }

    public void EnableSharing(
        Guid publicTunGuid,
        Guid privateHotspotGuid,
        bool allowReplaceExistingPublic,
        bool forceClearExisting)
    {
        EnsureElevated("configure legacy Internet Connection Sharing (ICS)");

        if (publicTunGuid == Guid.Empty)
        {
            throw new ArgumentException("Public TUN adapter GUID cannot be empty.", nameof(publicTunGuid));
        }

        if (privateHotspotGuid == Guid.Empty)
        {
            throw new ArgumentException("Private hotspot adapter GUID cannot be empty.", nameof(privateHotspotGuid));
        }

        if (publicTunGuid == privateHotspotGuid)
        {
            throw new TunHotspotException(
                ErrorCodes.InvalidArguments,
                "Public TUN interface and private hotspot interface cannot be the same adapter.",
                ExitCode.GeneralError);
        }

        WithHNetConnections(connections =>
            ExecuteEnableSharingCore(
                connections,
                publicTunGuid,
                privateHotspotGuid,
                allowReplaceExistingPublic,
                forceClearExisting));
    }

    internal static void ExecuteEnableSharingCore(
        IReadOnlyList<IHNetConnectionHandle> connections,
        Guid publicTunGuid,
        Guid privateHotspotGuid,
        bool allowReplaceExistingPublic,
        bool forceClearExisting)
    {
        var publicConn = connections.FirstOrDefault(c => c.ParsedGuid == publicTunGuid);
        if (publicConn is null)
        {
            throw new TunHotspotException(
                ErrorCodes.IcsInterfaceNotVisible,
                $"Target TUN adapter ({publicTunGuid:D}) is not exposed in Windows Network Connections (HNetCfg) and cannot be shared via legacy ICS.",
                ExitCode.CapabilityError,
                "Use WinRT mode ('tunhotspot start --mode winrt') or choose a TUN/TAP adapter exposed in Network Connections.");
        }

        var privateConn = connections.FirstOrDefault(c => c.ParsedGuid == privateHotspotGuid);
        if (privateConn is null)
        {
            throw new TunHotspotException(
                ErrorCodes.IcsInterfaceNotVisible,
                $"Active hotspot private interface ({privateHotspotGuid:D}) is hidden from legacy ICS (Case 2: IcsHidden). Traditional 'Local Area Connection*' sharing cannot bind to this Wi-Fi Direct adapter.",
                ExitCode.CapabilityError,
                "Use WinRT mode ('tunhotspot start --mode winrt' or 'tunhotspot start'), which binds the TUN ConnectionProfile directly without legacy ICS.");
        }

        var otherShared = connections
            .Where(c =>
                c.InitialSharingEnabled &&
                c.ParsedGuid != publicTunGuid &&
                c.ParsedGuid != privateHotspotGuid)
            .ToList();

        bool publicAlreadyPublic = publicConn.InitialSharingEnabled && publicConn.InitialSharingRole == SharingTypePublic;
        bool privateAlreadyPrivate = privateConn.InitialSharingEnabled && privateConn.InitialSharingRole == SharingTypePrivate;

        // Idempotent when already bound as exact (Public=0, Private=1) with no other connection sharing.
        if (publicAlreadyPublic && privateAlreadyPrivate && otherShared.Count == 0)
        {
            return;
        }

        var unauthorizedConflicts = new List<IHNetConnectionHandle>();

        foreach (var other in otherShared)
        {
            if (other.InitialSharingRole == SharingTypePublic)
            {
                if (!allowReplaceExistingPublic && !forceClearExisting)
                {
                    unauthorizedConflicts.Add(other);
                }
            }
            else if (!forceClearExisting)
            {
                // Never silently clobber another Private (1) or unknown ICS connection (e.g., VMnet8 / LAN).
                unauthorizedConflicts.Add(other);
            }
        }

        if (!forceClearExisting)
        {
            if (publicConn.InitialSharingEnabled && publicConn.InitialSharingRole != SharingTypePublic)
            {
                unauthorizedConflicts.Add(publicConn);
            }

            if (privateConn.InitialSharingEnabled && privateConn.InitialSharingRole != SharingTypePrivate)
            {
                unauthorizedConflicts.Add(privateConn);
            }
        }

        if (unauthorizedConflicts.Count > 0)
        {
            var conflictingLabels = unauthorizedConflicts
                .Select(c => $"'{c.Name}' ({c.GuidText})")
                .Distinct(StringComparer.OrdinalIgnoreCase);

            throw new TunHotspotException(
                ErrorCodes.HotspotConflict,
                $"Legacy Internet Connection Sharing (ICS) is already enabled on {string.Join(", ", conflictingLabels)}.",
                ExitCode.HotspotConflict,
                "Disable existing sharing in Network Connections (ncpa.cpl), or rerun with '--force' to clear existing ICS rules first.");
        }

        if (!publicConn.HasConfig || !privateConn.HasConfig)
        {
            throw new TunHotspotException(
                ErrorCodes.StartFailed,
                "HNetCfg did not return INetSharingConfiguration objects for the selected connections.",
                ExitCode.OperationFailed,
                "Verify the 'Internet Connection Sharing (ICS)' (SharedAccess) Windows service is not disabled.");
        }

        foreach (var existing in otherShared)
        {
            if (!existing.HasConfig)
            {
                throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    $"Cannot clear existing ICS sharing on '{existing.Name}' ({existing.GuidText}): sharing configuration unavailable.",
                    ExitCode.OperationFailed);
            }
        }

        // Record pre-mutation snapshot of all currently shared connections for best-effort rollback.
        var snapshot = connections
            .Where(c => c.InitialSharingEnabled)
            .Select(c => new SharingSnapshotEntry(c, c.InitialSharingRole ?? SharingTypePublic))
            .ToList();

        bool mutated = false;
        bool touchedPublic = false;
        bool touchedPrivate = false;

        try
        {
            // Minimal-diff: preserve privateConn untouched when it is already Private (1) to avoid DHCP/DNS flap.
            if (privateConn.InitialSharingEnabled && privateConn.InitialSharingRole != SharingTypePrivate)
            {
                mutated = true;
                touchedPrivate = true;
                DisableConnectionOrThrow(privateConn);
            }

            if (publicConn.InitialSharingEnabled && publicConn.InitialSharingRole != SharingTypePublic)
            {
                mutated = true;
                touchedPublic = true;
                DisableConnectionOrThrow(publicConn);
            }

            // Clear conflicting Private connections (when --force is set) before clearing existing Public connections.
            foreach (var otherPrivate in otherShared.Where(c => c.InitialSharingRole != SharingTypePublic))
            {
                mutated = true;
                DisableConnectionOrThrow(otherPrivate);
            }

            foreach (var otherPublic in otherShared.Where(c => c.InitialSharingRole == SharingTypePublic))
            {
                mutated = true;
                DisableConnectionOrThrow(otherPublic);
            }

            if (!publicAlreadyPublic)
            {
                mutated = true;
                touchedPublic = true;
                publicConn.EnableSharing(SharingTypePublic);
            }

            if (!privateAlreadyPrivate)
            {
                mutated = true;
                touchedPrivate = true;
                privateConn.EnableSharing(SharingTypePrivate);
            }

            // Read-back verification via fresh INetSharingConfiguration state for both endpoints.
            var (pubEnabled, pubRole) = publicConn.ReadLiveSharingState();
            var (privEnabled, privRole) = privateConn.ReadLiveSharingState();

            if (!pubEnabled || pubRole != SharingTypePublic ||
                !privEnabled || privRole != SharingTypePrivate)
            {
                throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    $"ICS read-back verification failed after configuring sharing: TUN '{publicConn.Name}' ({publicTunGuid:D}) state=(enabled={pubEnabled}, role={pubRole?.ToString() ?? "none"}), hotspot '{privateConn.Name}' ({privateHotspotGuid:D}) state=(enabled={privEnabled}, role={privRole?.ToString() ?? "none"}).",
                    ExitCode.OperationFailed,
                    "Verify the Windows 'Internet Connection Sharing (ICS)' (SharedAccess) service is enabled and retry.");
            }
        }
        catch (Exception ex)
        {
            if (mutated)
            {
                RestoreSnapshotBestEffort(snapshot, publicConn, privateConn, touchedPublic, touchedPrivate);
            }

            if (ex is TunHotspotException)
            {
                throw;
            }

            throw new TunHotspotException(
                ErrorCodes.StartFailed,
                $"Failed to enable legacy ICS sharing between TUN '{publicConn.Name}' ({publicTunGuid:D}) and hotspot '{privateConn.Name}' ({privateHotspotGuid:D}): {UnwrapExceptionMessage(ex)}",
                ExitCode.OperationFailed,
                "Verify the Windows 'Internet Connection Sharing (ICS)' (SharedAccess) service is enabled and retry.",
                ex);
        }
    }

    private static void DisableConnectionOrThrow(IHNetConnectionHandle conn)
    {
        try
        {
            conn.DisableSharing();
        }
        catch (Exception ex) when (ex is not TunHotspotException)
        {
            throw new TunHotspotException(
                ErrorCodes.StartFailed,
                $"Failed to clear existing ICS sharing on '{conn.Name}' ({conn.GuidText}): {UnwrapExceptionMessage(ex)}",
                ExitCode.OperationFailed,
                "Open ncpa.cpl -> Sharing tab and uncheck Internet Connection Sharing manually, then retry.",
                ex);
        }
    }

    private static void RestoreSnapshotBestEffort(
        IReadOnlyList<SharingSnapshotEntry> snapshot,
        IHNetConnectionHandle publicConn,
        IHNetConnectionHandle privateConn,
        bool touchedPublic,
        bool touchedPrivate)
    {
        if (touchedPrivate && !snapshot.Any(s => ReferenceEquals(s.Handle, privateConn) && s.Role == SharingTypePrivate))
        {
            try { privateConn.DisableSharing(); } catch { }
        }

        if (touchedPublic && !snapshot.Any(s => ReferenceEquals(s.Handle, publicConn) && s.Role == SharingTypePublic))
        {
            try { publicConn.DisableSharing(); } catch { }
        }

        foreach (var entry in snapshot.OrderBy(s => s.Role == SharingTypePublic ? 0 : 1))
        {
            try
            {
                var (liveEnabled, liveRole) = entry.Handle.ReadLiveSharingState();
                if (liveEnabled && liveRole == entry.Role)
                {
                    continue;
                }

                if (liveEnabled && liveRole != entry.Role)
                {
                    entry.Handle.DisableSharing();
                }

                entry.Handle.EnableSharing(entry.Role);
            }
            catch
            {
                // Best-effort rollback of pre-mutation ICS snapshot.
            }
        }
    }

    public void DisableSharing(Guid publicTunGuid, Guid? privateHotspotGuid)
    {
        EnsureElevated("disable legacy Internet Connection Sharing (ICS)");

        WithHNetConnections(connections =>
        {
            if (privateHotspotGuid.HasValue && privateHotspotGuid.Value != Guid.Empty)
            {
                var privateConn = connections.FirstOrDefault(c => c.ParsedGuid == privateHotspotGuid.Value);
                if (privateConn is { InitialSharingEnabled: true, HasConfig: true })
                {
                    try
                    {
                        privateConn.DisableSharing();
                    }
                    catch (Exception ex)
                    {
                        throw new TunHotspotException(
                            ErrorCodes.StopFailed,
                            $"Failed to disable ICS sharing on hotspot interface '{privateConn.Name}' ({privateHotspotGuid.Value:D}): {UnwrapExceptionMessage(ex)}",
                            ExitCode.OperationFailed,
                            "Open ncpa.cpl and disable Internet Connection Sharing manually.",
                            ex);
                    }
                }
            }

            if (publicTunGuid != Guid.Empty)
            {
                var publicConn = connections.FirstOrDefault(c => c.ParsedGuid == publicTunGuid);
                if (publicConn is { InitialSharingEnabled: true, HasConfig: true })
                {
                    try
                    {
                        publicConn.DisableSharing();
                    }
                    catch (Exception ex)
                    {
                        throw new TunHotspotException(
                            ErrorCodes.StopFailed,
                            $"Failed to disable ICS sharing on TUN interface '{publicConn.Name}' ({publicTunGuid:D}): {UnwrapExceptionMessage(ex)}",
                            ExitCode.OperationFailed,
                            "Open ncpa.cpl and disable Internet Connection Sharing manually.",
                            ex);
                    }
                }
            }
        });
    }

    private void EnsureElevated(string actionDescription)
    {
        if (!IsElevated)
        {
            throw new TunHotspotException(
                ErrorCodes.ElevationRequired,
                $"Administrator privileges are required to {actionDescription}.",
                ExitCode.CapabilityError,
                "Open an Administrator PowerShell / Command Prompt and re-run the command.");
        }
    }

    private static bool CheckWindowsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static ProbeAttempt TryProbeViaHNetCfg()
    {
        object? hnetShare = null;
        var comObjects = new List<object>();

        try
        {
            var comType = Type.GetTypeFromProgID("HNetCfg.HNetShare", throwOnError: false);
            if (comType is null)
            {
                return ProbeAttempt.Fail("HNetCfg.HNetShare COM class is not registered.");
            }

            hnetShare = Activator.CreateInstance(comType);
            if (hnetShare is null)
            {
                return ProbeAttempt.Fail("Failed to instantiate HNetCfg.HNetShare.");
            }

            var enumConn = comType.InvokeMember(
                "EnumEveryConnection",
                BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                binder: null,
                target: hnetShare,
                args: null);

            if (enumConn is not null && Marshal.IsComObject(enumConn))
            {
                comObjects.Add(enumConn);
            }

            var entries = new List<HNetConnectionEntry>();
            var visibleGuids = new HashSet<Guid>();

            if (enumConn is IEnumerable enumerable)
            {
                foreach (var conn in enumerable)
                {
                    if (conn is null)
                    {
                        continue;
                    }

                    if (Marshal.IsComObject(conn))
                    {
                        comObjects.Add(conn);
                    }

                    try
                    {
                        var props = comType.InvokeMember(
                            "NetConnectionProps",
                            BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                            binder: null,
                            target: hnetShare,
                            args: new[] { conn });

                        if (props is not null && Marshal.IsComObject(props))
                        {
                            comObjects.Add(props);
                        }

                        var name = InvokeStringProperty(props, "Name");
                        var guidText = InvokeStringProperty(props, "Guid");
                        var deviceName = InvokeStringProperty(props, "DeviceName");

                        if (Guid.TryParse(guidText, out var parsedGuid) && parsedGuid != Guid.Empty)
                        {
                            visibleGuids.Add(parsedGuid);
                        }

                        bool? sharingEnabled = null;
                        string? sharingType = null;

                        try
                        {
                            var config = comType.InvokeMember(
                                "INetSharingConfigurationForINetConnection",
                                BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                                binder: null,
                                target: hnetShare,
                                args: new[] { conn });

                            if (config is not null)
                            {
                                if (Marshal.IsComObject(config))
                                {
                                    comObjects.Add(config);
                                }

                                if (InvokeProperty(config, "SharingEnabled") is bool enabled)
                                {
                                    sharingEnabled = enabled;
                                    if (enabled)
                                    {
                                        var rawRole = InvokeProperty(config, "SharingConnectionType");
                                        if (rawRole is not null)
                                        {
                                            var roleInt = Convert.ToInt32(rawRole);
                                            sharingType = roleInt switch
                                            {
                                                SharingTypePublic => "Public",
                                                SharingTypePrivate => "Private",
                                                _ => roleInt.ToString()
                                            };
                                        }
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Sharing configuration may be unreadable without elevation; keep connection entry.
                        }

                        entries.Add(new HNetConnectionEntry
                        {
                            Name = name,
                            Guid = guidText,
                            DeviceName = deviceName,
                            SharingEnabled = sharingEnabled,
                            SharingConnectionType = sharingType
                        });
                    }
                    catch
                    {
                        // Skip inaccessible individual COM connection items.
                    }
                }
            }

            return ProbeAttempt.Ok(visibleGuids, entries);
        }
        catch (Exception ex)
        {
            return ProbeAttempt.Fail(UnwrapExceptionMessage(ex));
        }
        finally
        {
            ReleaseComObjects(comObjects);
            ReleaseComObject(hnetShare);
        }
    }

    private static ProbeAttempt TryProbeViaShellConnectionsFolder(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        try
        {
            var registryByName = ReadRegistryNetworkConnectionNames(adapters);
            var adaptersByName = adapters
                .Where(a => !string.IsNullOrWhiteSpace(a.Name) && a.Guid != Guid.Empty)
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            return RunInSta(() =>
            {
                object? shellApp = null;
                var comObjects = new List<object>();

                try
                {
                    var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: false);
                    if (shellType is null)
                    {
                        return ProbeAttempt.Fail("Shell.Application COM class is not registered.");
                    }

                    shellApp = Activator.CreateInstance(shellType);
                    if (shellApp is null)
                    {
                        return ProbeAttempt.Fail("Failed to instantiate Shell.Application.");
                    }

                    var folder = shellType.InvokeMember(
                        "NameSpace",
                        BindingFlags.InvokeMethod,
                        binder: null,
                        target: shellApp,
                        args: new object[] { NetworkConnectionsShellNamespace });

                    if (folder is null)
                    {
                        return ProbeAttempt.Fail("Shell Network Connections folder could not be opened.");
                    }

                    if (Marshal.IsComObject(folder))
                    {
                        comObjects.Add(folder);
                    }

                    var items = folder.GetType().InvokeMember(
                        "Items",
                        BindingFlags.InvokeMethod,
                        binder: null,
                        target: folder,
                        args: null);

                    if (items is null)
                    {
                        return ProbeAttempt.Ok(new HashSet<Guid>(), Array.Empty<HNetConnectionEntry>());
                    }

                    if (Marshal.IsComObject(items))
                    {
                        comObjects.Add(items);
                    }

                    var entries = new List<HNetConnectionEntry>();
                    var visibleGuids = new HashSet<Guid>();

                    int count = Convert.ToInt32(InvokeProperty(items, "Count") ?? 0);
                    for (int i = 0; i < count; i++)
                    {
                        var item = items.GetType().InvokeMember(
                            "Item",
                            BindingFlags.InvokeMethod,
                            binder: null,
                            target: items,
                            args: new object[] { i });

                        if (item is null)
                        {
                            continue;
                        }

                        if (Marshal.IsComObject(item))
                        {
                            comObjects.Add(item);
                        }

                        var connName = InvokeStringProperty(item, "Name");
                        if (string.IsNullOrWhiteSpace(connName))
                        {
                            continue;
                        }

                        var deviceName = TryGetFolderItemDetail(folder, item, 2);
                        Guid? matchedGuid = null;

                        if (adaptersByName.TryGetValue(connName, out var matchedAdapter))
                        {
                            matchedGuid = matchedAdapter.Guid;
                            if (string.IsNullOrWhiteSpace(deviceName))
                            {
                                deviceName = matchedAdapter.Description;
                            }
                        }
                        else if (registryByName.TryGetValue(connName, out var regGuid))
                        {
                            matchedGuid = regGuid;
                        }

                        if (matchedGuid.HasValue && matchedGuid.Value != Guid.Empty)
                        {
                            visibleGuids.Add(matchedGuid.Value);
                        }

                        entries.Add(new HNetConnectionEntry
                        {
                            Name = connName,
                            Guid = matchedGuid?.ToString("B").ToUpperInvariant() ?? string.Empty,
                            DeviceName = deviceName,
                            SharingEnabled = null,
                            SharingConnectionType = null
                        });
                    }

                    return ProbeAttempt.Ok(visibleGuids, entries);
                }
                catch (Exception ex)
                {
                    return ProbeAttempt.Fail(UnwrapExceptionMessage(ex));
                }
                finally
                {
                    ReleaseComObjects(comObjects);
                    ReleaseComObject(shellApp);
                }
            });
        }
        catch (Exception ex)
        {
            return ProbeAttempt.Fail(UnwrapExceptionMessage(ex));
        }
    }

    private static Dictionary<string, Guid> ReadRegistryNetworkConnectionNames(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        var map = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var liveAdapterGuids = adapters.Select(a => a.Guid).ToHashSet();

        try
        {
            using var networkRoot = Registry.LocalMachine.OpenSubKey(NetworkClassRegistryPath, writable: false);
            if (networkRoot is null)
            {
                return map;
            }

            foreach (var subKeyName in networkRoot.GetSubKeyNames())
            {
                if (!Guid.TryParse(subKeyName, out var guid) || guid == Guid.Empty)
                {
                    continue;
                }

                try
                {
                    using var connKey = networkRoot.OpenSubKey($@"{subKeyName}\Connection", writable: false);
                    var connName = connKey?.GetValue("Name") as string;
                    if (string.IsNullOrWhiteSpace(connName))
                    {
                        continue;
                    }

                    if (!map.TryGetValue(connName, out var existingGuid) ||
                        (!liveAdapterGuids.Contains(existingGuid) && liveAdapterGuids.Contains(guid)))
                    {
                        map[connName] = guid;
                    }
                }
                catch
                {
                    // Skip unreadable registry subkeys.
                }
            }
        }
        catch
        {
            // Degrade cleanly if registry access fails.
        }

        return map;
    }

    private static void WithHNetConnections(Action<IReadOnlyList<IHNetConnectionHandle>> action)
    {
        object? hnetShare = null;
        var comObjects = new List<object>();

        try
        {
            var comType = Type.GetTypeFromProgID("HNetCfg.HNetShare", throwOnError: false)
                ?? throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    "HNetCfg.HNetShare COM class is not registered on this Windows installation.",
                    ExitCode.OperationFailed);

            hnetShare = Activator.CreateInstance(comType)
                ?? throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    "Failed to instantiate HNetCfg.HNetShare COM object.",
                    ExitCode.OperationFailed);

            object? enumConn;
            try
            {
                enumConn = comType.InvokeMember(
                    "EnumEveryConnection",
                    BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                    binder: null,
                    target: hnetShare,
                    args: null);
            }
            catch (Exception ex)
            {
                throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    $"Failed to enumerate HNetCfg connections: {UnwrapExceptionMessage(ex)}",
                    ExitCode.OperationFailed,
                    "Ensure you are running as Administrator and the 'Network Connections' (Netman) service is active.",
                    ex);
            }

            if (enumConn is not null && Marshal.IsComObject(enumConn))
            {
                comObjects.Add(enumConn);
            }

            var liveConnections = new List<IHNetConnectionHandle>();
            if (enumConn is IEnumerable enumerable)
            {
                foreach (var conn in enumerable)
                {
                    if (conn is null)
                    {
                        continue;
                    }

                    if (Marshal.IsComObject(conn))
                    {
                        comObjects.Add(conn);
                    }

                    var props = comType.InvokeMember(
                        "NetConnectionProps",
                        BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                        binder: null,
                        target: hnetShare,
                        args: new[] { conn });

                    if (props is not null && Marshal.IsComObject(props))
                    {
                        comObjects.Add(props);
                    }

                    var name = InvokeStringProperty(props, "Name");
                    var guidText = InvokeStringProperty(props, "Guid");
                    Guid? parsedGuid = Guid.TryParse(guidText, out var g) && g != Guid.Empty ? g : null;

                    object? config = null;
                    bool sharingEnabled = false;
                    int? sharingRole = null;

                    try
                    {
                        config = comType.InvokeMember(
                            "INetSharingConfigurationForINetConnection",
                            BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                            binder: null,
                            target: hnetShare,
                            args: new[] { conn });

                        if (config is not null)
                        {
                            if (Marshal.IsComObject(config))
                            {
                                comObjects.Add(config);
                            }

                            (sharingEnabled, sharingRole) = ReadSharingStateFromConfig(config);
                        }
                    }
                    catch
                    {
                        // Leave config null if unavailable for a pseudo-connection.
                    }

                    liveConnections.Add(new ComHNetConnectionHandle(
                        name: name,
                        guidText: guidText,
                        parsedGuid: parsedGuid,
                        comType: comType,
                        hnetShare: hnetShare,
                        rawConnection: conn,
                        config: config,
                        comObjects: comObjects,
                        initialSharingEnabled: sharingEnabled,
                        initialSharingRole: sharingRole));
                }
            }

            action(liveConnections);
        }
        finally
        {
            ReleaseComObjects(comObjects);
            ReleaseComObject(hnetShare);
        }
    }

    private static (bool Enabled, int? Role) ReadSharingStateFromConfig(object config)
    {
        if (InvokeProperty(config, "SharingEnabled") is bool b && b)
        {
            var rawRole = InvokeProperty(config, "SharingConnectionType");
            int? role = rawRole is not null ? Convert.ToInt32(rawRole) : null;
            return (true, role);
        }

        return (false, null);
    }

    private static T RunInSta<T>(Func<T> func)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return func();
        }

        T? result = default;
        Exception? captured = null;

        var thread = new Thread(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "TunHotspot-ShellStaProbe"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            throw new InvalidOperationException(UnwrapExceptionMessage(captured), captured);
        }

        return result!;
    }

    private static string TryGetFolderItemDetail(object folder, object item, int column)
    {
        try
        {
            var val = folder.GetType().InvokeMember(
                "GetDetailsOf",
                BindingFlags.InvokeMethod,
                binder: null,
                target: folder,
                args: new[] { item, column });
            return Convert.ToString(val)?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static object? InvokeProperty(object? target, string propertyName)
    {
        if (target is null)
        {
            return null;
        }

        return target.GetType().InvokeMember(
            propertyName,
            BindingFlags.GetProperty,
            binder: null,
            target: target,
            args: null);
    }

    private static void InvokeMethod(object target, string methodName, params object[] args)
    {
        target.GetType().InvokeMember(
            methodName,
            BindingFlags.InvokeMethod,
            binder: null,
            target: target,
            args: args.Length == 0 ? null : args);
    }

    private static string InvokeStringProperty(object? target, string propertyName)
    {
        try
        {
            return Convert.ToString(InvokeProperty(target, propertyName)) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string UnwrapExceptionMessage(Exception ex) =>
        ex is TargetInvocationException { InnerException: { } inner }
            ? inner.Message
            : ex.Message;

    private static void ReleaseComObjects(IReadOnlyList<object> comObjects)
    {
        for (int i = comObjects.Count - 1; i >= 0; i--)
        {
            ReleaseComObject(comObjects[i]);
        }
    }

    private static void ReleaseComObject(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    internal interface IHNetConnectionHandle
    {
        string Name { get; }
        string GuidText { get; }
        Guid? ParsedGuid { get; }
        bool HasConfig { get; }
        bool InitialSharingEnabled { get; }
        int? InitialSharingRole { get; }
        void DisableSharing();
        void EnableSharing(int role);
        (bool Enabled, int? Role) ReadLiveSharingState();
    }

    private sealed record SharingSnapshotEntry(
        IHNetConnectionHandle Handle,
        int Role);

    private sealed class ComHNetConnectionHandle : IHNetConnectionHandle
    {
        private readonly Type _comType;
        private readonly object _hnetShare;
        private readonly object _rawConnection;
        private readonly object? _config;
        private readonly List<object> _comObjects;

        public string Name { get; }
        public string GuidText { get; }
        public Guid? ParsedGuid { get; }
        public bool HasConfig => _config is not null;
        public bool InitialSharingEnabled { get; }
        public int? InitialSharingRole { get; }

        public ComHNetConnectionHandle(
            string name,
            string guidText,
            Guid? parsedGuid,
            Type comType,
            object hnetShare,
            object rawConnection,
            object? config,
            List<object> comObjects,
            bool initialSharingEnabled,
            int? initialSharingRole)
        {
            Name = name;
            GuidText = guidText;
            ParsedGuid = parsedGuid;
            _comType = comType;
            _hnetShare = hnetShare;
            _rawConnection = rawConnection;
            _config = config;
            _comObjects = comObjects;
            InitialSharingEnabled = initialSharingEnabled;
            InitialSharingRole = initialSharingRole;
        }

        public void DisableSharing()
        {
            if (_config is null)
            {
                throw new InvalidOperationException($"INetSharingConfiguration is unavailable for '{Name}'.");
            }

            InvokeMethod(_config, "DisableSharing");
        }

        public void EnableSharing(int role)
        {
            if (_config is null)
            {
                throw new InvalidOperationException($"INetSharingConfiguration is unavailable for '{Name}'.");
            }

            InvokeMethod(_config, "EnableSharing", role);
        }

        public (bool Enabled, int? Role) ReadLiveSharingState()
        {
            var freshConfig = _comType.InvokeMember(
                "INetSharingConfigurationForINetConnection",
                BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                binder: null,
                target: _hnetShare,
                args: new[] { _rawConnection });

            if (freshConfig is not null)
            {
                if (Marshal.IsComObject(freshConfig))
                {
                    _comObjects.Add(freshConfig);
                }

                return ReadSharingStateFromConfig(freshConfig);
            }

            return _config is not null ? ReadSharingStateFromConfig(_config) : (false, null);
        }
    }

    private sealed record ProbeAttempt(
        bool Success,
        IReadOnlySet<Guid> VisibleGuids,
        IReadOnlyList<HNetConnectionEntry> Connections,
        string? Error)
    {
        private static readonly IReadOnlySet<Guid> EmptySet = new HashSet<Guid>();

        public static ProbeAttempt Ok(IReadOnlySet<Guid> guids, IReadOnlyList<HNetConnectionEntry> connections) =>
            new(true, guids, connections, null);

        public static ProbeAttempt Fail(string error) =>
            new(false, EmptySet, Array.Empty<HNetConnectionEntry>(), error);
    }
}
