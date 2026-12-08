using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace EncryptionMinerControl.Services;

/// <summary>
/// Builds the pool worker name "{MachineName}_{MachineId}" so PCs with identical names (cloned images) stay distinguishable.
/// PC 이름이 같아도(이미지 복제 등) 풀에서 구분되도록 "{PC명}_{MachineId}" 워커명을 생성함. 261208Pjg
/// MachineId = first 6 hex of SHA-256(Windows MachineGuid | lowest physical MAC).
/// MachineGuid: 설치(sysprep)마다 다름 / MAC: 하드웨어마다 다름 -> 둘 중 하나만 달라도 ID가 달라짐.
/// Not stored in settings.json on purpose: a copied settings file must not carry another PC's ID.
/// settings.json에 저장하지 않음: 설정 파일을 다른 PC로 복사해도 ID가 따라가지 않게 하기 위함.
/// </summary>
public static class WorkerIdentity
{
    // Hex length of MachineId (6 hex = 24 bit) / MachineId 길이 (hex 6자리 = 24비트)
    public const int MachineIdLength = 6;

    private static readonly string[] VirtualAdapterKeywords =
    {
        "virtual", "hyper-v", "vmware", "virtualbox", "vbox", "tap-", "tap adapter", "wan miniport",
        "bluetooth", "vpn", "loopback", "pseudo", "teredo", "isatap", "npcap", "wireguard",
        "tailscale", "zerotier", "docker", "wsl"
    };

    private static readonly Lazy<string> CachedMachineId =
        new(() => ComputeMachineId(ReadWindowsMachineGuid(), GetLowestPhysicalMac()));

    public static string MachineId => CachedMachineId.Value;

    public static string WorkerBaseName => $"{Environment.MachineName}_{MachineId}";

    public static string CpuSuffix => $".{WorkerBaseName}_CPU";

    public static string GpuSuffix => $".{WorkerBaseName}_GPU";

    /// <summary>
    /// True when the worker is the auto-generated name of v1.1.4 and earlier ("{MachineName}_CPU/_GPU").
    /// 구버전(v1.1.4 이하) 자동 생성 워커명인지 판별 -> 새 형식으로 이전 대상.
    /// </summary>
    public static bool IsLegacyAutoWorker(string? worker, string kind)
        => !string.IsNullOrEmpty(worker) &&
           worker.Equals($"{Environment.MachineName}_{kind}", StringComparison.OrdinalIgnoreCase);

    internal static string ComputeMachineId(string? machineGuid, string? physicalMac)
    {
        string guid = (machineGuid ?? string.Empty).Trim().ToLowerInvariant();
        string mac = (physicalMac ?? string.Empty).Trim().ToUpperInvariant();

        // Fallback when neither source is readable: hash of the PC name (same behavior as before, still stable).
        // 두 값 모두 못 읽으면 PC명 해시로 대체 (안정적이지만 복제 PC 구분은 안 됨).
        string seed = guid.Length == 0 && mac.Length == 0
            ? $"name|{Environment.MachineName.ToUpperInvariant()}"
            : $"{guid}|{mac}";

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return Convert.ToHexString(hash)[..MachineIdLength].ToLowerInvariant();
    }

    private static string ReadWindowsMachineGuid()
    {
        if (!OperatingSystem.IsWindows()) return string.Empty;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid") as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    // Lowest MAC among physical Ethernet/Wi-Fi adapters (disconnected ones included for stability).
    // 물리 유선/무선 랜카드 MAC 중 가장 작은 값 (연결 끊긴 어댑터도 포함해 값 변동 최소화).
    internal static string GetLowestPhysicalMac()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.Wireless80211
                    or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.FastEthernetFx)
                .Where(n => !IsVirtualAdapter(n.Description) && !IsVirtualAdapter(n.Name))
                .Select(n => n.GetPhysicalAddress().ToString())
                .Where(m => m.Length == 12 && m != "000000000000")
                .OrderBy(m => m, StringComparer.Ordinal)
                .FirstOrDefault() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsVirtualAdapter(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (string keyword in VirtualAdapterKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
