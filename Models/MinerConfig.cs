using System.Text.Json.Serialization;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EncryptionMinerControl.Models;

public enum MinerType
{
    XMRig,
    Rigel
}

public class MinerConfig : INotifyPropertyChanged
{
    private string _executablePath = string.Empty;
    private string _algorithm = string.Empty;
    private string _walletAddress = string.Empty;
    private string _poolUrl = string.Empty;
    private string _extraArguments = string.Empty;
    private bool _enabled = false;

    public MinerType Type { get; set; }

    public string ExecutablePath
    {
        get => _executablePath;
        set
        {
            if (_executablePath == value) return;
            _executablePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSrbMiner));
            OnPropertyChanged(nameof(Name));
        }
    }

    public string Algorithm
    {
        get => _algorithm;
        set { _algorithm = value; OnPropertyChanged(); }
    }

    public string WalletAddress
    {
        get => _walletAddress;
        set { _walletAddress = value; OnPropertyChanged(); }
    }

    public string PoolUrl
    {
        get => _poolUrl;
        set { _poolUrl = value; OnPropertyChanged(); }
    }

    public string ExtraArguments
    {
        get => _extraArguments;
        set { _extraArguments = value; OnPropertyChanged(); }
    }

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public bool IsSrbMiner => Type != MinerType.XMRig &&
        ExecutablePath.Contains("SRBMiner", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string Name => Type == MinerType.XMRig
        ? "XMRig (CPU)"
        : (IsSrbMiner ? "SRBMiner (GPU)" : "Rigel (GPU)");

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? unk = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(unk));
    }
}

public class AppConfig
{
    public List<MinerConfig> Miners { get; set; } = new List<MinerConfig>();
    public bool IsIdleMiningEnabled { get; set; }
    public bool IsKeepAwakeEnabled { get; set; }
    public bool IsStartInTrayEnabled { get; set; }
    public bool IsStartInStealthEnabled { get; set; }
    public int KeepAwakeInterval { get; set; } = 300; // Default 5 minutes
    public int IdleMiningStartDelay { get; set; } = 60; // Default 60 seconds
    public bool IsAutoApplyUpdateOnError { get; set; } = false;

    // GitHub API block end time (UTC), persisted so restarts do not resume API calls early. 261208Pjg
    // GitHub API 차단 해제 시각 (UTC). 재시작해도 차단 유지되도록 저장.
    public DateTime? GitHubApiBlockedUntilUtc { get; set; }
}
