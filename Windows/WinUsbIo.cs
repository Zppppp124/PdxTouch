// WinUSB implementation adapted from MuNET-OSS/AquaMai (42d44d0), Apache-2.0. See LICENSE.AquaMai.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

#nullable enable
namespace PdxTouch.Sdk.Windows
{
    /// <summary>Windows USB discovery and native connections for touch and bulk interfaces.</summary>
    public static partial class WinUsbIo
    {
        /// <summary>Windows device path and PnP metadata used to select a USB interface.</summary>
        public sealed class DevicePath : ITouchInterface
        {
            /// <summary>Gets or sets the WinUSB interface path.</summary>
            public string Path { get; set; } = string.Empty;
            /// <summary>Gets or sets the product vendor.</summary>
            public ushort Vid { get; set; }
            /// <summary>Gets or sets the product identifier.</summary>
            public ushort Pid { get; set; }
            /// <summary>Gets or sets the composite interface number, zero for single-interface products.</summary>
            public byte InterfaceNumber { get; set; }
            /// <summary>Gets or sets the PnP instance ID.</summary>
            public string? InstanceId { get; set; }
            /// <summary>Gets or sets the descriptive name.</summary>
            public string? FriendlyName { get; set; }
            /// <summary>Gets or sets the hub and port paths.</summary>
            public string[]? LocationPaths { get; set; }
            /// <summary>Gets or sets the PnP location description.</summary>
            public string? LocationInformation { get; set; }

            /// <inheritdoc/>
            public ITouchConnection Open(byte endpoint)
            {
                return Device.Open(Path, endpoint);
            }

            /// <summary>Matches a serial number, port chain or descriptive identifier, ignoring case.</summary>
            /// <param name="identifier">Selector. A blank selector matches any interface.</param>
            /// <returns>True for a matching interface.</returns>
            public bool MatchesIdentifier(string? identifier)
            {
                identifier = identifier?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(identifier))
                {
                    return true;
                }

                if (MatchesText(InstanceId, identifier) ||
                    MatchesText(FriendlyName, identifier) ||
                    MatchesText(LocationInformation, identifier) ||
                    MatchesSerial(GetInterfaceSerial(Path), identifier))
                {
                    return true;
                }

                if (LocationPaths != null)
                {
                    foreach (var locationPath in LocationPaths)
                    {
                        if (MatchesLocation(locationPath, identifier))
                        {
                            return true;
                        }
                    }
                }

                return MatchesLocation(LocationInformation, identifier);
            }

            /// <summary>Searches a descriptive field without regard to case.</summary>
            /// <param name="value">Value to search.</param>
            /// <param name="identifier">Trimmed selector.</param>
            /// <returns>Whether the field contains the selector.</returns>
            private static bool MatchesText(string? value, string identifier)
            {
                return !string.IsNullOrEmpty(value) &&
                       value!.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            /// <summary>Compares an entire serial number without regard to case.</summary>
            /// <param name="value">Value to search.</param>
            /// <param name="identifier">Trimmed selector.</param>
            /// <returns>Whether the serial equals the selector.</returns>
            private static bool MatchesSerial(string? value, string identifier)
            {
                return !string.IsNullOrEmpty(value) &&
                       value!.Equals(identifier, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>Finds all present WinUSB interfaces for a product.</summary>
        /// <param name="vid">USB vendor.</param>
        /// <param name="pid">USB product.</param>
        /// <returns>Matching paths, or an empty list on non-Windows platforms.</returns>
        public static List<DevicePath> EnumerateWinUsbInterfaces(ushort vid, ushort pid)
        {
            return EnumerateWinUsbInterfacesCore(vid, pid, null, null, null);
        }

        /// <summary>Finds an interface by number, name and firmware-specific interface class.</summary>
        /// <param name="vid">USB vendor.</param>
        /// <param name="pid">USB product.</param>
        /// <param name="interfaceId">Interface number.</param>
        /// <param name="expectedInterfaceName">Required prefix of the friendly name.</param>
        /// <param name="expectedInterfaceGuid">Extra interface class GUID supplied by the firmware.</param>
        /// <returns>Matching paths, or an empty list on non-Windows platforms.</returns>
        public static List<DevicePath> EnumerateWinUsbInterfaces(
            ushort vid, ushort pid, byte interfaceId, string expectedInterfaceName, Guid expectedInterfaceGuid)
        {
            return EnumerateWinUsbInterfacesCore(vid, pid, interfaceId, expectedInterfaceName, expectedInterfaceGuid);
        }

        /// <summary>Enumerates present interfaces registered with the WinUSB service.</summary>
        /// <param name="vid">USB vendor ID.</param>
        /// <param name="pid">USB product ID.</param>
        /// <param name="interfaceId">Optional interface filter.</param>
        /// <param name="expectedInterfaceName">Optional friendly name prefix.</param>
        /// <param name="expectedInterfaceGuid">Optional firmware class GUID.</param>
        /// <returns>Unique matching paths in enumeration order.</returns>
        private static List<DevicePath> EnumerateWinUsbInterfacesCore(
            ushort vid, ushort pid, byte? interfaceId, string? expectedInterfaceName, Guid? expectedInterfaceGuid)
        {
            var result = new List<DevicePath>();
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                return result;
            }
            var set = SetupDiGetClassDevsW(IntPtr.Zero, "USB", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == IntPtr.Zero || set == new IntPtr(-1))
            {
                return result;
            }

            try
            {
                var info = new SP_DEVINFO_DATA();
                info.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

                for (var index = 0; SetupDiEnumDeviceInfo(set, index, ref info); index++)
                {
                    var hardwareIds = ReadStringArrayProperty(set, ref info, SPDRP_HARDWAREID);
                    if (!TryGetInterfaceNumber(hardwareIds, vid, pid, out var deviceInterfaceNumber))
                    {
                        continue;
                    }
                    if (interfaceId.HasValue && interfaceId.Value != deviceInterfaceNumber)
                    {
                        continue;
                    }
                    var service = ReadStringProperty(set, ref info, SPDRP_SERVICE);
                    if (!string.Equals(service, "WINUSB", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var deviceName = ReadStringProperty(set, ref info, SPDRP_FRIENDLYNAME);
                    if (!string.IsNullOrEmpty(expectedInterfaceName) &&
                        deviceName?.StartsWith(expectedInterfaceName, StringComparison.OrdinalIgnoreCase) != true)
                    {
                        continue;
                    }

                    var instanceId = ReadDeviceInstanceId(set, ref info);
                    if (string.IsNullOrEmpty(instanceId))
                    {
                        continue;
                    }

                    var guids = ReadDeviceInterfaceGuids(set, ref info);
                    if (guids.Count == 0 && !expectedInterfaceGuid.HasValue)
                    {
                        continue;
                    }

                    if (expectedInterfaceGuid.HasValue && !guids.Contains(expectedInterfaceGuid.Value))
                    {
                        guids.Add(expectedInterfaceGuid.Value);
                    }

                    foreach (var guid in guids)
                    {
                        var paths = EnumerateInterfaces(guid, instanceId!);
                        foreach (var path in paths)
                        {
                            if (path.Vid != vid || path.Pid != pid)
                            {
                                continue;
                            }
                            if (result.Exists(it => it.Path == path.Path))
                            {
                                continue;
                            }

                            result.Add(new DevicePath
                            {
                                Path = path.Path,
                                Vid = path.Vid,
                                Pid = path.Pid,
                                InterfaceNumber = deviceInterfaceNumber,
                                InstanceId = instanceId,
                                FriendlyName = deviceName,
                                LocationPaths = ReadStringArrayProperty(set, ref info, SPDRP_LOCATION_PATHS),
                                LocationInformation = ReadStringProperty(set, ref info, SPDRP_LOCATION_INFORMATION),
                            });
                        }
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }

            return result;
        }

        /// <summary>Looks up registered paths for a device instance and interface class.</summary>
        /// <param name="interfaceGuid">Interface class.</param>
        /// <param name="instanceId">Device instance ID.</param>
        /// <returns>Paths containing parseable product identifiers.</returns>
        private static List<DevicePath> EnumerateInterfaces(Guid interfaceGuid, string instanceId)
        {
            var result = new List<DevicePath>();
            var guid = interfaceGuid;
            if (CM_Get_Device_Interface_List_SizeW(out var length, ref guid, instanceId,
                    CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS || length <= 0)
            {
                return result;
            }

            var buffer = new char[length];
            var status = CM_Get_Device_Interface_ListW(ref guid, instanceId, buffer, buffer.Length,
                CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (status != CR_SUCCESS)
            {
                return result;
            }

            for (var start = 0; start < buffer.Length;)
            {
                var end = Array.IndexOf(buffer, '\0', start);
                if (end < 0 || end == start)
                {
                    break;
                }

                var path = new string(buffer, start, end - start);
                if (TryParseVidPid(path, out var pathVid, out var pathPid))
                {
                    result.Add(new DevicePath { Path = path, Vid = pathVid, Pid = pathPid });
                }
                start = end + 1;
            }

            return result;
        }

        /// <summary>Queries the PnP instance identifier.</summary>
        /// <param name="set">Open device information set.</param>
        /// <param name="info">Device within that set.</param>
        /// <returns>The identifier, or null on failure.</returns>
        private static string? ReadDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA info)
        {
            var instanceId = new StringBuilder(512);
            if (!SetupDiGetDeviceInstanceIdW(set, ref info, instanceId, instanceId.Capacity, out _))
            {
                return null;
            }

            return instanceId.ToString();
        }

        /// <summary>Finds the composite interface suffix for a matching product.</summary>
        /// <param name="hardwareIds">PnP hardware identifiers.</param>
        /// <param name="vid">USB vendor ID.</param>
        /// <param name="pid">USB product ID.</param>
        /// <param name="interfaceNumber">Matched interface number, defaulting to zero.</param>
        /// <returns>Whether the device matches the vendor and product.</returns>
        private static bool TryGetInterfaceNumber(string[]? hardwareIds, ushort vid, ushort pid, out byte interfaceNumber)
        {
            interfaceNumber = 0;
            if (hardwareIds == null)
            {
                return false;
            }

            var prefix = $"USB\\VID_{vid:X4}&PID_{pid:X4}";
            var matched = false;
            foreach (var hardwareId in hardwareIds)
            {
                if (!hardwareId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                matched = true;

                var interfacePart = "&MI_";
                var index = hardwareId.IndexOf(interfacePart, StringComparison.OrdinalIgnoreCase);
                // Only composite devices advertise MI_xx. A single interface defaults to zero.
                if (index >= 0 &&
                    index + interfacePart.Length + 2 <= hardwareId.Length &&
                    byte.TryParse(hardwareId.Substring(index + interfacePart.Length, 2),
                        System.Globalization.NumberStyles.HexNumber, null, out var parsed))
                {
                    interfaceNumber = parsed;
                    return true;
                }
            }

            return matched;
        }

        /// <summary>Extracts the segment following the USB product identifiers.</summary>
        /// <param name="path">Path to parse.</param>
        /// <returns>The serial segment, or null when absent.</returns>
        private static string? GetInterfaceSerial(string path)
        {
            var parts = path.Split('#');
            for (var i = 0; i + 1 < parts.Length; i++)
            {
                if (parts[i].IndexOf("vid_", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    parts[i].IndexOf("pid_", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return parts[i + 1];
                }
            }

            return null;
        }

        /// <summary>Matches descriptive text or an ordered USB port chain.</summary>
        /// <param name="deviceLocation">Windows device location.</param>
        /// <param name="targetLocation">Configured location.</param>
        /// <returns>Whether the location matches the selector.</returns>
        private static bool MatchesLocation(string? deviceLocation, string targetLocation)
        {
            if (string.IsNullOrEmpty(deviceLocation) || string.IsNullOrWhiteSpace(targetLocation))
            {
                return false;
            }

            if (deviceLocation!.Equals(targetLocation, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (deviceLocation!.IndexOf(targetLocation, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            var devicePorts = ExtractPortNumbers(deviceLocation!);
            var targetPorts = ExtractPortNumbers(targetLocation);
            if (devicePorts.Count == 0 || targetPorts.Count == 0)
            {
                return false;
            }
            if (devicePorts.Count < targetPorts.Count)
            {
                return false;
            }

            var matched = 0;
            for (var i = 0; i < devicePorts.Count && matched < targetPorts.Count; i++)
            {
                if (devicePorts[i] == targetPorts[matched])
                {
                    matched++;
                }
            }

            return matched == targetPorts.Count;
        }

        /// <summary>Reads port numbers from topology paths and dotted or dashed selectors.</summary>
        /// <param name="path">Path to parse.</param>
        /// <returns>Port numbers in route order.</returns>
        private static List<int> ExtractPortNumbers(string path)
        {
            var result = new List<int>();
            var usbMatches = System.Text.RegularExpressions.Regex.Matches(path, @"#USB\((\d+)\)");
            foreach (System.Text.RegularExpressions.Match match in usbMatches)
            {
                if (match.Groups.Count > 1 && int.TryParse(match.Groups[1].Value, out var port))
                {
                    result.Add(port);
                }
            }

            if (result.Count > 0)
            {
                return result;
            }

            foreach (var part in path.Split(new[] { '.', '-' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("bus", StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith("addr", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (int.TryParse(part.Trim(), out var port))
                {
                    result.Add(port);
                }
            }

            return result;
        }

        /// <summary>Checks both singular and plural interface class registrations.</summary>
        /// <param name="set">Open device information set.</param>
        /// <param name="info">Device within that set.</param>
        /// <returns>Registered interface classes, if present.</returns>
        private static List<Guid> ReadDeviceInterfaceGuids(IntPtr set, ref SP_DEVINFO_DATA info)
        {
            foreach (var propertyName in new[] { "DeviceInterfaceGUIDs", "DeviceInterfaceGUID" })
            {
                var bytes = ReadCustomDeviceProperty(set, ref info, propertyName)
                    ?? ReadDeviceRegistryValue(set, ref info, propertyName);
                if (bytes == null)
                {
                    continue;
                }

                var guids = ParseGuids(Encoding.Unicode.GetString(bytes));
                if (guids.Count > 0)
                {
                    return guids;
                }
            }

            return new List<Guid>();
        }

        /// <summary>Parses braced identifiers or a list of unbraced GUIDs.</summary>
        /// <param name="value">Value to search.</param>
        /// <returns>Valid interface class identifiers.</returns>
        private static List<Guid> ParseGuids(string value)
        {
            var result = new List<Guid>();
            for (var start = value.IndexOf('{'); start >= 0; start = value.IndexOf('{', start + 1))
            {
                var end = value.IndexOf('}', start + 1);
                if (end < 0)
                {
                    break;
                }

                if (Guid.TryParse(value.Substring(start, end - start + 1), out var guid))
                {
                    result.Add(guid);
                }
                start = end;
            }

            if (result.Count > 0)
            {
                return result;
            }

            // Some drivers omit braces in the GUID list.
            foreach (var part in value.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (Guid.TryParse(part.Trim(), out var guid))
                {
                    result.Add(guid);
                }
            }

            return result;
        }

        /// <summary>Decodes a UTF-16 device property.</summary>
        /// <param name="set">Open device information set.</param>
        /// <param name="info">Device within that set.</param>
        /// <param name="property">SetupAPI property index.</param>
        /// <returns>The property without trailing nulls, or null if unavailable.</returns>
        private static string? ReadStringProperty(IntPtr set, ref SP_DEVINFO_DATA info, uint property)
        {
            var bytes = ReadDeviceProperty(set, ref info, property);
            return bytes == null ? null : Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        }

        /// <summary>Splits a multi-string device property.</summary>
        /// <param name="set">Open device information set.</param>
        /// <param name="info">Device within that set.</param>
        /// <param name="property">SetupAPI property index.</param>
        /// <returns>Nonempty entries or null if unavailable.</returns>
        private static string[]? ReadStringArrayProperty(IntPtr set, ref SP_DEVINFO_DATA info, uint property)
        {
            var value = ReadStringProperty(set, ref info, property);
            return value?.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>Reads a standard SetupAPI property, retrying if the buffer is too small.</summary>
        /// <param name="set">Open device information set.</param>
        /// <param name="info">Device within that set.</param>
        /// <param name="property">SetupAPI property index.</param>
        /// <returns>The property bytes or null on failure.</returns>
        private static byte[]? ReadDeviceProperty(IntPtr set, ref SP_DEVINFO_DATA info, uint property)
        {
            var buffer = new byte[1024];
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (SetupDiGetDeviceRegistryPropertyW(set, ref info, property, out _, buffer, buffer.Length,
                        out var requiredSize))
                {
                    var result = new byte[requiredSize];
                    Array.Copy(buffer, result, requiredSize);
                    return result;
                }

                var error = Marshal.GetLastWin32Error();
                if (error != ERROR_INSUFFICIENT_BUFFER || requiredSize <= buffer.Length)
                {
                    return null;
                }
                buffer = new byte[requiredSize];
            }

            return null;
        }

        /// <summary>Reads a named device property using SetupAPI.</summary>
        /// <param name="set">Open device information set.</param>
        /// <param name="info">Device within that set.</param>
        /// <param name="propertyName">Name of the custom property.</param>
        /// <returns>The property bytes or null on failure.</returns>
        private static byte[]? ReadCustomDeviceProperty(IntPtr set, ref SP_DEVINFO_DATA info, string propertyName)
        {
            var buffer = new byte[1024];
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (SetupDiGetCustomDevicePropertyW(set, ref info, propertyName, 0, out _, buffer, buffer.Length,
                        out var requiredSize))
                {
                    var result = new byte[requiredSize];
                    Array.Copy(buffer, result, requiredSize);
                    return result;
                }

                var error = Marshal.GetLastWin32Error();
                if (error != ERROR_INSUFFICIENT_BUFFER || requiredSize <= buffer.Length)
                {
                    return null;
                }
                buffer = new byte[requiredSize];
            }

            return null;
        }

        /// <summary>Looks up a device registration value when SetupAPI has no property.</summary>
        /// <param name="set">Open device information set.</param>
        /// <param name="info">Device within that set.</param>
        /// <param name="valueName">Registry value name.</param>
        /// <returns>The value bytes or null on failure.</returns>
        private static byte[]? ReadDeviceRegistryValue(IntPtr set, ref SP_DEVINFO_DATA info, string valueName)
        {
            var key = SetupDiOpenDevRegKey(set, ref info, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
            if (key == IntPtr.Zero || key == new IntPtr(-1))
            {
                return null;
            }

            try
            {
                var buffer = new byte[1024];
                var size = (uint)buffer.Length;
                var result = RegQueryValueExW(key, valueName, IntPtr.Zero, out _, buffer, ref size);
                if (result == ERROR_MORE_DATA)
                {
                    buffer = new byte[size];
                    result = RegQueryValueExW(key, valueName, IntPtr.Zero, out _, buffer, ref size);
                }

                if (result != ERROR_SUCCESS)
                {
                    return null;
                }
                if (size < buffer.Length)
                {
                    Array.Resize(ref buffer, (int)size);
                }
                return buffer;
            }
            finally
            {
                RegCloseKey(key);
            }
        }

        /// <summary>Reads hexadecimal identifiers from an interface path.</summary>
        /// <param name="path">Path to parse.</param>
        /// <param name="vid">USB vendor ID.</param>
        /// <param name="pid">USB product ID.</param>
        /// <returns>Whether both product identifiers are valid.</returns>
        private static bool TryParseVidPid(string path, out ushort vid, out ushort pid)
        {
            vid = 0;
            pid = 0;
            var lower = path.ToLowerInvariant();
            var vi = lower.IndexOf("vid_", StringComparison.Ordinal);
            var pi = lower.IndexOf("pid_", StringComparison.Ordinal);
            if (vi < 0 || pi < 0 || vi > lower.Length - 8 || pi > lower.Length - 8)
            {
                return false;
            }
            return ushort.TryParse(lower.Substring(vi + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out vid)
                   && ushort.TryParse(lower.Substring(pi + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out pid);
        }
    }
}
