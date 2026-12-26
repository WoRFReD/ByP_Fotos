using System.Management;
using System.Text.RegularExpressions;
using AsistenteFotosAndroid.Models;
using MediaDevices;

namespace AsistenteFotosAndroid.Services;

public class UsbAndroidDetector
{
    private static readonly Dictionary<string, string> KnownAndroidVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["04E8"] = "Samsung",
        ["2717"] = "Xiaomi",
        ["18D1"] = "Google Pixel",
        ["22B8"] = "Motorola",
        ["12D1"] = "Huawei / Honor",
        ["2A70"] = "OnePlus",
        ["22D9"] = "OPPO / Realme",
        ["0FCE"] = "Sony",
        ["1004"] = "LG",
        ["2D95"] = "Vivo",
        ["0BB4"] = "HTC",
        ["19D2"] = "ZTE",
        ["2B4C"] = "Nothing",
        ["2A45"] = "Meizu",
        ["05C6"] = "Android (Qualcomm)",
        ["0E8D"] = "Android (MediaTek)"
    };

    private static readonly Regex VidRegex = new(@"VID_([0-9A-Fa-f]{4})", RegexOptions.Compiled);

    public static bool IsRealPortablePhoneDevice(MediaDevice device)
    {
        string id = device.DeviceId ?? string.Empty;
        string friendly = device.FriendlyName ?? string.Empty;
        string desc = device.Description ?? string.Empty;

        // Windows WPD exposes USB external hard drives, pendrives, and SD card readers as "wpdbusenum" / "usbstor" / "storage#volume".
        // These are NOT Android phones — skip them!
        if (id.Contains("wpdbusenum", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("usbstor", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("storage#volume", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("swd#wpdbusenum", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Also skip raw drive-letter labels like "E:\" or "Disco local (D:)"
        if (friendly.Length == 3 && friendly[1] == ':' && friendly[2] == '\\')
            return false;
        if (desc.Contains("Mass Storage", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("USB Drive", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    public DetectedPhoneInfo Detect()
    {
        // 1. First check Windows Portable Devices (MTP/PTP), strictly excluding USB hard drives & pendrives!
        try
        {
            var devices = MediaDevice.GetDevices()
                .Where(IsRealPortablePhoneDevice)
                .ToList();
            foreach (var device in devices)
            {
                string friendly = !string.IsNullOrWhiteSpace(device.FriendlyName)
                    ? device.FriendlyName
                    : (!string.IsNullOrWhiteSpace(device.Description) ? device.Description : "Teléfono Android");

                // Skip non-phone storage like cameras/card readers only if obviously not a phone?
                // Most MTP devices on Windows are phones/tablets; we inspect them carefully.
                try
                {
                    device.Connect();
                    // Re-read FriendlyName/Model after Connect() as some Android phones expose the user-custom name only once connected
                    string connectedName = !string.IsNullOrWhiteSpace(device.FriendlyName)
                        ? device.FriendlyName.Trim()
                        : (!string.IsNullOrWhiteSpace(device.Model) ? device.Model.Trim() : friendly);
                    if (!string.IsNullOrWhiteSpace(connectedName))
                        friendly = connectedName;

                    var drives = device.GetDrives();
                    var rootDirs = drives.Length > 0
                        ? drives.Select(d => d.RootDirectory).ToList()
                        : device.GetRootDirectory().EnumerateDirectories().ToList();

                    string brand = InferBrand(device.Manufacturer, friendly);

                    if (rootDirs.Count > 0)
                    {
                        ulong totalBytes = 0;
                        ulong freeBytes = 0;
                        foreach (var d in drives)
                        {
                            try
                            {
                                totalBytes += (ulong)Math.Max(0L, d.TotalSize);
                                freeBytes += (ulong)Math.Max(0L, d.TotalFreeSpace);
                            }
                            catch
                            {
                                // Some MTP devices don't report capacity
                            }
                        }

                        var info = new DetectedPhoneInfo
                        {
                            Status = DeviceConnectionStatus.Ready,
                            Brand = brand,
                            DisplayName = friendly,
                            DeviceId = device.DeviceId,
                            StorageCount = rootDirs.Count,
                            TotalStorageBytes = totalBytes,
                            FreeStorageBytes = freeBytes
                        };
                        device.Disconnect();
                        return info;
                    }
                    else
                    {
                        var info = new DetectedPhoneInfo
                        {
                            Status = DeviceConnectionStatus.LockedOrNoStorage,
                            Brand = brand,
                            DisplayName = friendly,
                            DeviceId = device.DeviceId,
                            StorageCount = 0
                        };
                        PopulateBrandHints(info);
                        device.Disconnect();
                        return info;
                    }
                }
                catch
                {
                    try { if (device.IsConnected) device.Disconnect(); } catch { }
                }
            }
        }
        catch
        {
            // Ignore WPD enumeration glitches during USB plug-in transitions
        }

        // 2. No MTP device found -> Check if an Android phone is plugged in as "Charging Only" via USB VID
        var usbBrand = DetectUsbChargingAndroidBrand();
        if (!string.IsNullOrEmpty(usbBrand))
        {
            var info = new DetectedPhoneInfo
            {
                Status = DeviceConnectionStatus.ChargingOnly,
                Brand = usbBrand,
                DisplayName = $"Móvil {usbBrand}"
            };
            PopulateBrandHints(info);
            return info;
        }

        return new DetectedPhoneInfo
        {
            Status = DeviceConnectionStatus.Disconnected
        };
    }

    private static string? DetectUsbChargingAndroidBrand()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Name, PNPClass FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\\\VID_%'");
            using var results = searcher.Get();

            foreach (ManagementObject obj in results)
            {
                string deviceId = obj["DeviceID"]?.ToString() ?? string.Empty;
                string name = obj["Name"]?.ToString() ?? string.Empty;
                string pnpClass = obj["PNPClass"]?.ToString() ?? string.Empty;

                // Ignore generic hubs, Bluetooth, cameras, HID mice/keyboards
                if (pnpClass.Equals("HIDClass", StringComparison.OrdinalIgnoreCase) ||
                    pnpClass.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                    pnpClass.Equals("Camera", StringComparison.OrdinalIgnoreCase) ||
                    pnpClass.Equals("AudioEndpoint", StringComparison.OrdinalIgnoreCase) ||
                    pnpClass.Equals("Mouse", StringComparison.OrdinalIgnoreCase) ||
                    pnpClass.Equals("Keyboard", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var match = VidRegex.Match(deviceId);
                if (match.Success)
                {
                    string vid = match.Groups[1].Value;
                    if (KnownAndroidVendors.TryGetValue(vid, out var brand))
                    {
                        // Avoid false positives with Qualcomm/MediaTek built-in Wi-Fi/BT adapters
                        if ((vid.Equals("05C6", StringComparison.OrdinalIgnoreCase) ||
                             vid.Equals("0E8D", StringComparison.OrdinalIgnoreCase)) &&
                            (name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("Wireless", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        return brand;
                    }
                }
            }
        }
        catch
        {
            // WMI query failed or unavailable
        }

        return null;
    }

    private static string InferBrand(string? manufacturer, string friendlyName)
    {
        string combined = $"{manufacturer} {friendlyName}".ToLowerInvariant();
        if (combined.Contains("samsung") || combined.Contains("galaxy") || combined.Contains("sm-")) return "Samsung";
        if (combined.Contains("xiaomi") || combined.Contains("redmi") || combined.Contains("poco")) return "Xiaomi";
        if (combined.Contains("pixel") || combined.Contains("google")) return "Google Pixel";
        if (combined.Contains("motorola") || combined.Contains("moto")) return "Motorola";
        if (combined.Contains("huawei")) return "Huawei";
        if (combined.Contains("honor")) return "Honor";
        if (combined.Contains("oppo")) return "OPPO";
        if (combined.Contains("realme")) return "Realme";
        if (combined.Contains("oneplus")) return "OnePlus";
        if (combined.Contains("vivo")) return "Vivo";
        if (combined.Contains("sony") || combined.Contains("xperia")) return "Sony";
        return string.IsNullOrWhiteSpace(manufacturer) ? "Android" : manufacturer.Trim();
    }

    private static void PopulateBrandHints(DetectedPhoneInfo info)
    {
        switch (info.Brand)
        {
            case "Samsung":
                info.BrandHintTitle = "Hemos detectado tu móvil Samsung";
                info.BrandHintSteps =
                    "1. Desbloquea la pantalla de tu Samsung (con tu PIN, patrón o huella).\n" +
                    "2. Si aparece un aviso que dice «¿Permitir acceso a los datos del teléfono?», pulsa en PERMITIR.\n" +
                    "3. Si no sale el aviso, desliza el dedo desde arriba hacia abajo, toca en «Cargando este dispositivo por USB» y elige «Transferir archivos / Android Auto» (mejor que «Transferir imágenes» para ver también WhatsApp).";
                break;

            case "Xiaomi":
                info.BrandHintTitle = "Hemos detectado tu móvil Xiaomi / Redmi";
                info.BrandHintSteps =
                    "1. Desbloquea la pantalla de tu Xiaomi.\n" +
                    "2. En la pantalla debería salir un cuadro abajo que dice «Usar USB para»: toca en «Transferir archivos».\n" +
                    "3. Si no aparece, desliza la barra desde arriba, toca en «Cargando este dispositivo por USB» y elige «Transferir archivos».";
                break;

            default:
                info.BrandHintTitle = $"Hemos detectado tu móvil {info.Brand}";
                info.BrandHintSteps =
                    "1. Desbloquea la pantalla de tu móvil (pon tu PIN, patrón o huella).\n" +
                    "2. Desliza el dedo desde la parte superior de la pantalla hacia abajo.\n" +
                    "3. Toca en la notificación que dice «Cargando este dispositivo por USB».\n" +
                    "4. Elige la opción «Transferir archivos» o «Transferir fotos».";
                break;
        }
    }
}
