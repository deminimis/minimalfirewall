using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Net;

namespace MinimalFirewall
{
    public delegate bool TryParseHandler<T>(string value, [NotNullWhen(true)] out T? result);

    public static class ParsingUtility
    {
        public static List<T> ParseStringToList<T>(string? input, TryParseHandler<T> tryParse)
        {
            if (string.IsNullOrEmpty(input) || input.Trim() == "*")
            {
                return [];
            }
            var results = new List<T>();
            var parts = input.Split(',');
            foreach (var part in parts)
            {
                if (tryParse(part.Trim(), out T? result) && result != null)
                {
                    results.Add(result);
                }
            }
            return results;
        }
    }

    public static class ValidationUtility
    {
        private static readonly HashSet<string> _reservedKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "LocalSubnet", "DNS", "DHCP", "WINS", "DefaultGateway"
        };

        public static bool ValidatePortString(string portString, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (string.IsNullOrWhiteSpace(portString) || portString == "*")
            {
                return true;
            }

            var parts = portString.Split(',');
            foreach (var part in parts)
            {
                var trimmedPart = part.Trim();
                if (string.IsNullOrEmpty(trimmedPart))
                {
                    continue;
                }

                if (trimmedPart.Contains('-'))
                {
                    var rangeParts = trimmedPart.Split('-');
                    if (rangeParts.Length != 2 ||
                        !ushort.TryParse(rangeParts[0], out ushort start) ||
                        !ushort.TryParse(rangeParts[1], out ushort end) ||
                        start > end)
                    {
                        errorMessage = $"Invalid port range '{trimmedPart}'. Must be in 'start-end' format (e.g., 80-88).";
                        return false;
                    }
                }
                else if (!ushort.TryParse(trimmedPart, out _))
                {
                    errorMessage = $"Invalid port number '{trimmedPart}'. Must be a number between 0 and 65535.";
                    return false;
                }
            }
            return true;
        }

        public static bool ValidateAddressString(string addressString, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (string.IsNullOrWhiteSpace(addressString) || addressString == "*")
            {
                return true;
            }

            var parts = addressString.Split(',');
            foreach (var part in parts)
            {
                var trimmedPart = part.Trim();
                if (string.IsNullOrEmpty(trimmedPart))
                {
                    continue;
                }

                if (_reservedKeywords.Contains(trimmedPart))
                {
                    continue;
                }

                if (!IPAddress.TryParse(trimmedPart, out _) && !TypedObjects.IPAddressRange.TryParse(trimmedPart, out _))
                {
                    errorMessage = $"Invalid IP address, range, or keyword: '{trimmedPart}'.";
                    return false;
                }
            }
            return true;
        }

        public static bool ValidateIcmpString(string icmpString, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (string.IsNullOrWhiteSpace(icmpString) || icmpString == "*")
            {
                return true;
            }

            var parts = icmpString.Split(',');
            foreach (var part in parts)
            {
                var trimmedPart = part.Trim();
                if (string.IsNullOrEmpty(trimmedPart))
                {
                    continue;
                }

                var icmpParts = trimmedPart.Split(':');
                if (icmpParts.Length > 2)
                {
                    errorMessage = $"Invalid ICMP format '{trimmedPart}'. Use 'type' or 'type:code'.";
                    return false;
                }

                if (!byte.TryParse(icmpParts[0], out _))
                {
                    errorMessage = $"Invalid ICMP type '{icmpParts[0]}'. Must be a number between 0 and 255.";
                    return false;
                }

                if (icmpParts.Length == 2 && !byte.TryParse(icmpParts[1], out _))
                {
                    errorMessage = $"Invalid ICMP code '{icmpParts[1]}'. Must be a number between 0 and 255.";
                    return false;
                }
            }
            return true;
        }
    }


    public static class FileUtility
    {
        // Write to uniquely named temp file in destination, then replace
        public static void WriteAllTextAtomic(string path, string contents)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(contents);

            string destinationPath = Path.GetFullPath(path);
            string? destinationDirectory = Path.GetDirectoryName(destinationPath);

            if (string.IsNullOrEmpty(destinationDirectory))
            {
                throw new ArgumentException(
                    "The destination path must include a valid directory.",
                    nameof(path));
            }

            string tempPath = Path.Combine(
                destinationDirectory,
                $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

            try
            {
                File.WriteAllText(tempPath, contents);
                File.Move(tempPath, destinationPath, overwrite: true);
            }
            finally
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup only. Do not mask a write or move failure.
                }
            }
        }
    }

    public static partial class PathResolver
    {
        private static readonly Dictionary<string, string> _deviceMap = [];
        private static readonly Dictionary<string, string> _envVarMap = [];

        static PathResolver()
        {
            try
            {
                var driveLetters = Directory.GetLogicalDrives().Select(d => d[0..2]);
                foreach (var drive in driveLetters)
                {
                    var targetPath = new StringBuilder(4096);
                    if (QueryDosDevice(drive, targetPath, targetPath.Capacity) != 0)
                    {
                        string rawDevicePath = targetPath.ToString();
                        int nullIndex = rawDevicePath.IndexOf('\0');
                        if (nullIndex >= 0)
                        {
                            rawDevicePath = rawDevicePath.Substring(0, nullIndex);
                        }
                        rawDevicePath = rawDevicePath.Trim().TrimEnd('\\');
                        if (!string.IsNullOrEmpty(rawDevicePath))
                        {
                            _deviceMap[rawDevicePath] = drive;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] PathResolver failed to build DOS device map: {ex.Message}");
            }

            var specialFolders = new[]
            {
                Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.System,
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.Windows
            };
            foreach (var folder in specialFolders)
            {
                try
                {
                    string path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
                    if (!string.IsNullOrEmpty(path))
                    {
                        string envVar = $"%{folder}%";
                        _envVarMap[path] = envVar;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WARN] PathResolver failed to map special folder {folder}: {ex.Message}");
                }
            }
        }

        public static string ConvertToEnvironmentPath(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath))
            {
                return absolutePath;
            }

            foreach (var kvp in _envVarMap.OrderByDescending(x => x.Key.Length))
            {
                if (absolutePath.StartsWith(kvp.Key, StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Value + absolutePath.Substring(kvp.Key.Length);
                }
            }

            return absolutePath;
        }

        public static string ConvertFromEnvironmentPath(string environmentPath)
        {
            if (string.IsNullOrEmpty(environmentPath))
            {
                return environmentPath;
            }

            try
            {
                return Environment.ExpandEnvironmentVariables(environmentPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] ConvertFromEnvironmentPath failed: {ex.Message}");
                return environmentPath;
            }
        }

        internal static bool IsSystemApplication(string? path) =>
            string.Equals(path, "System", StringComparison.OrdinalIgnoreCase);

        public static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            // Windows Firewall uses this literal for the kernel, not a relative filename.
            if (IsSystemApplication(path))
            {
                return "System";
            }

            string expandedPath;
            try
            {
                expandedPath = Environment.ExpandEnvironmentVariables(path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] NormalizePath failed to expand environment variables: {ex.Message}");
                return path;
            }

            if (File.Exists(expandedPath))
            {
                try
                {
                    string? dir = Path.GetDirectoryName(expandedPath);
                    string file = Path.GetFileName(expandedPath);
                    if (dir != null)
                    {
                        string? actualPath = Directory.EnumerateFiles(dir, file).FirstOrDefault();
                        if (!string.IsNullOrEmpty(actualPath))
                        {
                            return actualPath;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WARN] NormalizePath failed to resolve actual file casing: {ex.Message}");
                }
            }

            try
            {
                if (Path.IsPathRooted(expandedPath))
                {
                    return Path.GetFullPath(expandedPath);
                }

                string basePath = AppContext.BaseDirectory;
                return Path.GetFullPath(Path.Combine(basePath, expandedPath));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] NormalizePath failed to get full path: {ex.Message}");
                return path;
            }
        }

        public static string ConvertDevicePathToDrivePath(string devicePath)
        {
            if (string.IsNullOrEmpty(devicePath))
            {
                return devicePath;
            }

            if (devicePath.Length > 1 && devicePath[1] == ':' && char.IsLetter(devicePath[0]))
            {
                return devicePath;
            }

            var matchingDevice = _deviceMap.Keys.FirstOrDefault(d => devicePath.StartsWith(d, StringComparison.OrdinalIgnoreCase));

            if (matchingDevice != null)
            {
                string relativePath = devicePath.Substring(matchingDevice.Length);
                if (relativePath.StartsWith('\\') && _deviceMap[matchingDevice].EndsWith('\\'))
                {
                    relativePath = relativePath.TrimStart('\\');
                }
                else if (!relativePath.StartsWith('\\') && !_deviceMap[matchingDevice].EndsWith('\\'))
                {
                    relativePath = "\\" + relativePath;
                }

                return _deviceMap[matchingDevice] + relativePath;
            }

            return devicePath;
        }

        [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchMax);
    }
}
