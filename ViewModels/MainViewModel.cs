using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.ComponentModel;
using System.Text;
using EncryptionMinerControl.Models;
using EncryptionMinerControl.Services;

namespace EncryptionMinerControl.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    // [Korea] 설정 파일 경로를 절대 경로로 지정하여 스케줄러 실행 시 경로 문제 해결
    private static string ConfigFile => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json");
    
    public MinerViewModel XmrigMiner { get; private set; }
    public MinerViewModel RigelMiner { get; private set; }

    public ICommand SaveConfigCommand { get; }
    public ICommand AutoConfigCommand { get; }
    public ICommand ResetConfigCommand { get; }

    private System.Windows.Threading.DispatcherTimer _idleTimer;
    private bool _isIdleMiningEnabled;

    public bool IsIdleMiningEnabled
    {
        get => _isIdleMiningEnabled;
        set
        {
             if (_isIdleMiningEnabled != value)
             {
                 _isIdleMiningEnabled = value;
                 OnPropertyChanged();
             }
        }
    }

    // Keep Awake Settings
    private bool _isKeepAwakeEnabled;
    public bool IsKeepAwakeEnabled
    {
        get => _isKeepAwakeEnabled;
        set { _isKeepAwakeEnabled = value; OnPropertyChanged(); }
    }

    private bool _isStartInTrayEnabled;
    public bool IsStartInTrayEnabled
    {
        get => _isStartInTrayEnabled;
        set { _isStartInTrayEnabled = value; OnPropertyChanged(); }
    }

    private bool _isStartInStealthEnabled;
    public bool IsStartInStealthEnabled
    {
        get => _isStartInStealthEnabled;
        set { _isStartInStealthEnabled = value; OnPropertyChanged(); }
    }

    private int _keepAwakeInterval = 60;
    public int KeepAwakeInterval
    {
        get => _keepAwakeInterval;
        set 
        {
            // Enforce minimum 5 seconds
            int val = value < 5 ? 5 : value;
            _keepAwakeInterval = val; 
            OnPropertyChanged();
            OnPropertyChanged(nameof(KeepAwakeProgress));
        }
    }

    // Admin & Elevated Startup / 관리자 권한 확인 및 작업 스케줄러 자동 시작
    public bool IsAdmin { get; } = AdminHelper.IsRunningAsAdmin();
    public bool IsNotAdmin => !IsAdmin;
    public string AdminStatusText => IsAdmin
        ? "Running as Administrator (MSR / GPU Fan Control Active)"
        : "Standard User (Restart as Admin for MSR & GPU Fan Control)";

    private bool _isAutoStartAdminEnabled;
    private bool _isAutoStartAdminTouched;
    public bool IsAutoStartAdminEnabled
    {
        get => _isAutoStartAdminEnabled;
        set
        {
            if (_isAutoStartAdminEnabled == value) return;
            _isAutoStartAdminTouched = true;
            var (success, message) = AdminHelper.SetStartupTask(value);
            _isAutoStartAdminEnabled = AdminHelper.IsStartupTaskRegistered();
            OnPropertyChanged();
            if (!success)
            {
                System.Windows.MessageBox.Show(
                    $"Failed to update Windows Startup Task: {message}",
                    "Admin Startup",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
    }

    public ICommand RestartAsAdminCommand { get; }

    // unMineable Balance Monitoring / unMineable 잔고 및 출금 진행률 조회
    private readonly System.Windows.Threading.DispatcherTimer _unmineableTimer;
    private int _healthTickCounter;
    private bool _isRefreshingUnmineable;
    private string _unmineableBalanceText = "Loading...";
    public string UnmineableBalanceText
    {
        get => _unmineableBalanceText;
        private set { _unmineableBalanceText = value; OnPropertyChanged(); }
    }

    private string _unmineableMetaText = "Checking unMineable API...";
    public string UnmineableMetaText
    {
        get => _unmineableMetaText;
        private set { _unmineableMetaText = value; OnPropertyChanged(); }
    }

    private double _unmineableProgress;
    public double UnmineableProgress
    {
        get => _unmineableProgress;
        private set { _unmineableProgress = value; OnPropertyChanged(); }
    }

    public ICommand RefreshUnmineableCommand { get; }

    // GitHub Releases Update State / GitHub 릴리즈 업데이트 상태 (오류 감지 자동 확인 + 수동 업데이트)
    public string CurrentVersionText => $"v{UpdateService.GetCurrentVersion().ToString(3)}";

    private bool _isAutoApplyUpdateOnError;
    public bool IsAutoApplyUpdateOnError
    {
        get => _isAutoApplyUpdateOnError;
        set { if (_isAutoApplyUpdateOnError != value) { _isAutoApplyUpdateOnError = value; OnPropertyChanged(); } }
    }

    private string _updateStatusText = "Ready (auto-checks only when a miner error occurs)";
    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set { _updateStatusText = value; OnPropertyChanged(); }
    }

    private UpdateInfo? _pendingUpdate;
    public bool HasAvailableUpdate => _pendingUpdate?.IsUpdateAvailable == true;

    private bool _isUpdateBusy;
    public bool IsUpdateBusy
    {
        get => _isUpdateBusy;
        private set
        {
            if (_isUpdateBusy != value)
            {
                _isUpdateBusy = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanCheckUpdate));
                OnPropertyChanged(nameof(CanApplyUpdate));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool CanCheckUpdate => !IsUpdateBusy;
    public bool CanApplyUpdate => !IsUpdateBusy && HasAvailableUpdate;

    private DateTime? _lastAutoUpdateCheckUtc;
    public event Action<string, string>? AppAlertRaised;

    public ICommand CheckUpdateCommand { get; }
    public ICommand ApplyUpdateCommand { get; }
    public ICommand DownloadSrbMinerCommand { get; }

    // GPU Miner Backend & Algorithm Presets / GPU 마이너 백엔드·권장 알고리즘 프리셋 선택기
    private static readonly GpuAlgorithmPreset[] AllGpuPresets =
    [
        new("PearlPoW (pearlhash) - RTX 20xx+ 최고 수익", "SRBMiner-MULTI", "pearlhash", "stratum+ssl://pearlpow-asia.unmineable.com:443", "--disable-cpu --disable-worker-watchdog --gpu-off-temperature 90 --hashrate-report-interval 600 --log-file \"srbminer_pearlpow_log.txt\" --log-file-mode 1"),
        new("Quantus (quantus) - GTX / 3GB+ 전 GPU 추천", "SRBMiner-MULTI", "quantus", "stratum+ssl://quantus-asia.unmineable.com:443", "--disable-cpu --disable-worker-watchdog --gpu-off-temperature 90 --hashrate-report-interval 600 --log-file \"srbminer_quantus_log.txt\" --log-file-mode 1"),
        new("Autolykos2 (autolykos2) - 4GB+ 저전력", "SRBMiner-MULTI", "autolykos2", "stratum+ssl://autolykos-asia.unmineable.com:443", "--disable-cpu --disable-worker-watchdog --gpu-off-temperature 90 --hashrate-report-interval 600 --log-file \"srbminer_autolykos_log.txt\" --log-file-mode 1"),
        new("Octopus (octopus) - 8GB+ NVIDIA 고수익", "Rigel", "octopus", "stratum+ssl://octopus-asia.unmineable.com:443", "--no-strict-ssl --no-tui --stats-interval 600 --temp-limit tc[80-90]tm[105-115] --fan-control 100 --log-file \"rigel_octopus_log.txt\""),
        new("Autolykos2 (autolykos2) - 4GB+ 저발열", "Rigel", "autolykos2", "stratum+ssl://autolykos-asia.unmineable.com:443", "--no-strict-ssl --no-tui --stats-interval 600 --temp-limit tc[80-90]tm[105-115] --fan-control 100 --log-file \"rigel_autolykos_log.txt\""),
        new("Etchash (etchash) - 4GB+ 안정형", "Rigel", "etchash", "stratum+ssl://etchash-asia.unmineable.com:443", "--no-strict-ssl --no-tui --stats-interval 600 --temp-limit tc[80-90]tm[105-115] --fan-control 100 --log-file \"rigel_etchash_log.txt\"")
    ];

    public IReadOnlyList<string> AvailableGpuBackends { get; } = ["SRBMiner-MULTI", "Rigel"];
    public ObservableCollection<GpuAlgorithmPreset> AvailableGpuPresets { get; } = new();

    private bool _isSyncingGpuSelectors;
    private string _selectedGpuBackend = "SRBMiner-MULTI";
    public string SelectedGpuBackend
    {
        get => _selectedGpuBackend;
        set
        {
            if (string.IsNullOrEmpty(value) || _selectedGpuBackend == value) return;
            _selectedGpuBackend = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadGpuMinerButtonText));

            if (!_isSyncingGpuSelectors)
            {
                OnUserChangedGpuBackend(value);
            }
        }
    }

    private GpuAlgorithmPreset? _selectedGpuPreset;
    public GpuAlgorithmPreset? SelectedGpuPreset
    {
        get => _selectedGpuPreset;
        set
        {
            if (_selectedGpuPreset == value) return;
            _selectedGpuPreset = value;
            OnPropertyChanged();

            if (!_isSyncingGpuSelectors && value != null)
            {
                ApplyGpuPreset(value, RigelMiner.Config.ExecutablePath);
            }
        }
    }

    public string DownloadGpuMinerButtonText => SelectedGpuBackend == "Rigel" ? "DOWNLOAD RIGEL" : "DOWNLOAD SRBMINER";

    // Configurable Idle Delay
    private int _idleMiningStartDelay = 60;
    public int IdleMiningStartDelay
    {
        get => _idleMiningStartDelay;
        set 
        { 
            _idleMiningStartDelay = value; 
            OnPropertyChanged(); 
            OnPropertyChanged(nameof(IdleMiningStartDelayString));
            OnPropertyChanged(nameof(IdleProgress)); 
        }
    }

    public string IdleMiningStartDelayString
    {
        get => _idleMiningStartDelay.ToString();
        set
        {
            if (int.TryParse(value, out int result))
            {
                // Validate Min 5s
                if (result < 5) result = 5;
                IdleMiningStartDelay = result;
            }
            else
            {
                // Invalid input fallback
                IdleMiningStartDelay = 60;
            }
            OnPropertyChanged(); // Refresh UI if value was coerced
        }
    }

    // Stealth Mode
    private bool _isStealthMode;
    public bool IsStealthMode
    {
        get => _isStealthMode;
        set 
        { 
            _isStealthMode = value; 
            OnPropertyChanged(); 
            OnPropertyChanged(nameof(IsNotStealthMode)); 
        }
    }
    public bool IsNotStealthMode => !IsStealthMode;

    public ICommand EnterStealthModeCommand { get; }

    // Virtual Idle Logic State
    private double _lastSystemIdleTime;
    private double _virtualIdleAccumulator;
    private bool _justJiggled;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, int dwExtraInfo);
    
    private const uint MOUSEEVENTF_MOVE = 0x0001;

    private double _currentIdleSeconds;
    public double CurrentIdleSeconds
    {
        get => _currentIdleSeconds;
        set { _currentIdleSeconds = value; OnPropertyChanged(); OnPropertyChanged(nameof(IdleProgress)); }
    }

    public double IdleProgress => Math.Min((CurrentIdleSeconds / (double)IdleMiningStartDelay) * 100, 100);

    // Keep Awake Visualization
    private double _timeUntilNextJiggle;
    public double TimeUntilNextJiggle
    {
        get => _timeUntilNextJiggle;
        set { _timeUntilNextJiggle = value; OnPropertyChanged(); OnPropertyChanged(nameof(KeepAwakeProgress)); }
    }

    public double KeepAwakeProgress 
    {
        get 
        {
            if (KeepAwakeInterval <= 0) return 0;
            // Progress goes from 0 to 100 as time approaches interval
            double elapsed = KeepAwakeInterval - TimeUntilNextJiggle;
            return Math.Min((elapsed / KeepAwakeInterval) * 100, 100);
        }
    }
    
    public MainViewModel()
    {
        SaveConfigCommand = new RelayCommand(_ => SaveConfig(showNotification: true));
        AutoConfigCommand = new RelayCommand(_ => _ = AutoConfigureAsync(), _ => CanCheckUpdate);
        ResetConfigCommand = new RelayCommand(_ => ResetToBatchDefaults());
        EnterStealthModeCommand = new RelayCommand(_ => IsStealthMode = true);
        RestartAsAdminCommand = new RelayCommand(_ => RestartAsAdmin());
        RefreshUnmineableCommand = new RelayCommand(_ => _ = RefreshUnmineableStatsAsync());
        CheckUpdateCommand = new RelayCommand(_ => _ = CheckForUpdateManualAsync(), _ => CanCheckUpdate);
        ApplyUpdateCommand = new RelayCommand(_ => _ = ApplyPendingUpdateAsync(silent: false), _ => CanApplyUpdate);
        DownloadSrbMinerCommand = new RelayCommand(_ => _ = DownloadSelectedGpuMinerAsync(), _ => CanCheckUpdate);
        
        var config = LoadConfig();

        // Ensure we have configs for both
        var xmrigConfig = config.Miners.FirstOrDefault(m => m.Type == MinerType.XMRig) 
                          ?? new MinerConfig { Type = MinerType.XMRig };
        
        var rigelConfig = config.Miners.FirstOrDefault(m => m.Type == MinerType.Rigel) 
                          ?? new MinerConfig { Type = MinerType.Rigel };

        XmrigMiner = new MinerViewModel(xmrigConfig);
        RigelMiner = new MinerViewModel(rigelConfig);

        // Fill missing pool/algorithm/wallet with user defaults on startup / 시작 시 풀·알고리즘·지갑 누락분 자동 보완
        bool hadXmrigWallet = !string.IsNullOrWhiteSpace(XmrigMiner.Config.WalletAddress);
        bool hadRigelWallet = !string.IsNullOrWhiteSpace(RigelMiner.Config.WalletAddress);
        ApplyFactoryDefaults(overwrite: false);
        // Worker = "{PC명}_{MachineId}_CPU/GPU". Legacy auto names "{PC명}_CPU/GPU" are migrated; custom names are kept.
        // 워커명에 MachineId 추가. 구버전 자동 워커명만 새 형식으로 이전하고 사용자 지정 이름은 유지. 261208Pjg
        bool workerMigrated = false;
        bool legacyCpuWorker = WorkerIdentity.IsLegacyAutoWorker(GetWorkerName(XmrigMiner.Config.WalletAddress), "CPU");
        bool legacyGpuWorker = WorkerIdentity.IsLegacyAutoWorker(GetWorkerName(RigelMiner.Config.WalletAddress), "GPU");
        if (!hadXmrigWallet || !HasWorkerSuffix(XmrigMiner.Config.WalletAddress) || legacyCpuWorker)
        {
            XmrigMiner.Config.WalletAddress = NormalizeWalletWorker(XmrigMiner.Config.WalletAddress, WorkerIdentity.CpuSuffix);
            workerMigrated |= legacyCpuWorker;
        }
        if (!hadRigelWallet || !HasWorkerSuffix(RigelMiner.Config.WalletAddress) || legacyGpuWorker)
        {
            RigelMiner.Config.WalletAddress = NormalizeWalletWorker(RigelMiner.Config.WalletAddress, WorkerIdentity.GpuSuffix);
            workerMigrated |= legacyGpuWorker;
        }
        if (workerMigrated)
        {
            SaveConfig(); // Persist migrated worker names / 이전된 워커명 settings.json 반영
        }
        SyncGpuSelectorsFromConfig();
        RigelMiner.Config.PropertyChanged += (_, e) =>
        {
            if (!_isSyncingGpuSelectors && e.PropertyName is nameof(MinerConfig.ExecutablePath) or nameof(MinerConfig.Algorithm))
            {
                SyncGpuSelectorsFromConfig();
            }
        };

        // Idle Timer (1Hz)
        _idleTimer = new System.Windows.Threading.DispatcherTimer();
        _idleTimer.Interval = TimeSpan.FromSeconds(1);
        _idleTimer.Tick += IdleTimer_Tick;
        _idleTimer.Start();

        // unMineable Stats Timer (5 min)
        _unmineableTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(5)
        };
        _unmineableTimer.Tick += (_, _) => _ = RefreshUnmineableStatsAsync();
        _unmineableTimer.Start();
        _ = RefreshUnmineableStatsAsync();

        // Subscribe to miner status and health changes for Stealth Status
        XmrigMiner.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName is nameof(MinerViewModel.Status) or nameof(MinerViewModel.HealthStatus)) UpdateStealthStatus();
        };
        RigelMiner.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName is nameof(MinerViewModel.Status) or nameof(MinerViewModel.HealthStatus)) UpdateStealthStatus();
        };
        XmrigMiner.AlertRaised += OnMinerAlertRaised;
        RigelMiner.AlertRaised += OnMinerAlertRaised;
        
        UpdateStealthStatus(); // Initial state

        // Persist GitHub API blocks so they survive restarts / API 차단 시각을 settings.json에 저장해 재시작 후에도 유지. 261208Pjg
        UpdateService.ApiRateLimited += OnGitHubApiRateLimited;

        // Non-blocking startup checks / 기동 지연 방지를 위한 비동기 초기화
        _ = LoadStartupTaskStatusAsync();
        _ = Task.Run(CleanupZombieMiners);
        _ = MigrateDeprecatedGpuConfigOnStartupAsync();
    }

    private void RestartAsAdmin()
    {
        Cleanup();
        if (AdminHelper.RestartAsAdmin())
        {
            System.Windows.Application.Current.Shutdown();
        }
        else
        {
            _idleTimer.Start();
            _unmineableTimer.Start();
        }
    }

    private async Task RefreshUnmineableStatsAsync()
    {
        if (_isRefreshingUnmineable) return;
        _isRefreshingUnmineable = true;

        try
        {
            string coin = string.Empty;
            string address = string.Empty;
            if (!UnmineableService.TryParseWallet(XmrigMiner.Config.WalletAddress, out coin, out address) &&
                !UnmineableService.TryParseWallet(RigelMiner.Config.WalletAddress, out coin, out address))
            {
                UnmineableBalanceText = "Wallet not configured";
                UnmineableMetaText = "Set COIN:ADDRESS format in Settings";
                UnmineableProgress = 0;
                return;
            }

            var stats = await UnmineableService.FetchStatsAsync(coin, address);
            if (stats == null)
            {
                UnmineableMetaText = $"API fetch failed ({DateTime.Now:HH:mm:ss})";
                return;
            }

            UnmineableBalanceText = $"{stats.Balance:F6} / {stats.PaymentThreshold:0.##} {stats.Coin}";
            UnmineableProgress = stats.ProgressPercent;
            UnmineableMetaText = $"{stats.ProgressPercent:F1}%  |  Online Workers: {stats.OnlineWorkers}  |  Updated: {stats.UpdatedAt:HH:mm:ss}";
        }
        finally
        {
            _isRefreshingUnmineable = false;
        }
    }

    private void OnMinerAlertRaised(string title, string message)
    {
        _ = CheckForUpdateOnErrorAsync(title);
    }

    // Trigger update check only when miner errors happen / 마이너 오류 발생 시에만 백그라운드 업데이트 확인 (30분 쿨다운)
    private async Task CheckForUpdateOnErrorAsync(string errorTitle)
    {
        if (IsUpdateBusy) return;
        if (_lastAutoUpdateCheckUtc != null &&
            (DateTime.UtcNow - _lastAutoUpdateCheckUtc.Value) < TimeSpan.FromMinutes(30))
        {
            return;
        }
        if (UpdateService.ApiRateLimitedUntilUtc is DateTime apiBlockedUntil)
        {
            // Pause auto-check whenever the GitHub API is blocked anywhere in the app (update, miner download, restored block).
            // 앱 어디서든(업데이트·마이너 다운로드·재시작 복원) API 차단 중이면 자동 확인도 보류. 261208Pjg
            UpdateStatusText = $"GitHub API rate limited - auto-check paused until {apiBlockedUntil.ToLocalTime():HH:mm} ({errorTitle})";
            return;
        }

        _lastAutoUpdateCheckUtc = DateTime.UtcNow;
        IsUpdateBusy = true;
        int jitterSec = Random.Shared.Next(10, 121);
        UpdateStatusText = $"Error detected ({errorTitle}) - checking GitHub in {jitterSec}s...";
        bool shouldAutoApply = false;

        try
        {
            // Spread concurrent update checks across multiple PCs / 다수 PC 동시 풀 장애 시 요청 분산
            await Task.Delay(TimeSpan.FromSeconds(jitterSec));
            UpdateStatusText = $"Error detected ({errorTitle}) - checking GitHub Releases...";
            var info = await UpdateService.CheckForUpdateAsync();
            if (info == null)
            {
                UpdateStatusText = $"Error ({errorTitle}) - no compatible release asset found";
                return;
            }

            if (info.IsUpdateAvailable)
            {
                SetPendingUpdate(info);
                UpdateStatusText = $"New release {info.TagName} available (triggered by {errorTitle})";
                AppAlertRaised?.Invoke("Update Available", $"오류({errorTitle}) 감지 후 새 버전({info.TagName})이 발견됨. Settings에서 업데이트 가능.");
                shouldAutoApply = IsAutoApplyUpdateOnError;
            }
            else
            {
                UpdateStatusText = $"Checked after {errorTitle}: already up to date ({CurrentVersionText})";
            }
        }
        catch (GitHubRateLimitException ex)
        {
            // Global block is already set by UpdateService; next auto-check is skipped until ex.ResetUtc.
            // 전역 차단은 UpdateService가 설정함. 리셋 시각까지 다음 자동 확인 생략. 261208Pjg
            UpdateStatusText = $"GitHub rate limited ({errorTitle}) - next auto-check after {ex.ResetUtc.ToLocalTime():HH:mm}";
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Auto-check failed ({errorTitle}): {ex.Message}";
        }
        finally
        {
            IsUpdateBusy = false;
        }

        if (shouldAutoApply)
        {
            await ApplyPendingUpdateAsync(silent: true);
        }
    }

    private async Task CheckForUpdateManualAsync()
    {
        if (IsUpdateBusy) return;
        IsUpdateBusy = true;
        UpdateStatusText = "Checking GitHub Releases...";
        bool shouldApplyNow = false;

        try
        {
            var info = await UpdateService.CheckForUpdateAsync();
            if (info == null)
            {
                UpdateStatusText = "No compatible release asset found on GitHub.";
                System.Windows.MessageBox.Show(
                    "GitHub Releases에서 호환되는 업데이트 파일을 찾지 못함.",
                    "Software Update",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!info.IsUpdateAvailable)
            {
                SetPendingUpdate(null);
                UpdateStatusText = $"Up to date ({CurrentVersionText})";
                System.Windows.MessageBox.Show(
                    $"현재 최신 버전({CurrentVersionText})을 사용 중임.\nGitHub 최신 릴리즈: {info.TagName}",
                    "Software Update",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            SetPendingUpdate(info);
            double sizeMb = info.AssetSize / (1024.0 * 1024.0);
            UpdateStatusText = $"New release {info.TagName} available ({sizeMb:F1} MB)";

            var result = System.Windows.MessageBox.Show(
                $"새 버전이 확인됨!\n\n" +
                $"현재 버전: {CurrentVersionText}\n" +
                $"최신 버전: {info.TagName}\n" +
                $"파일: {info.AssetName} ({sizeMb:F1} MB)\n\n" +
                $"지금 다운로드해 업데이트를 적용하고 프로그램을 재시작할까요?\n" +
                $"(settings.json 및 Miners 폴더는 유지됨)",
                "Update Available",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            shouldApplyNow = result == MessageBoxResult.Yes;
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update check failed: {ex.Message}";
            System.Windows.MessageBox.Show(
                $"업데이트 확인 실패: {ex.Message}",
                "Software Update",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            IsUpdateBusy = false;
        }

        if (shouldApplyNow)
        {
            await ApplyPendingUpdateAsync(silent: false);
        }
    }

    private async Task ApplyPendingUpdateAsync(bool silent)
    {
        var target = _pendingUpdate;
        if (IsUpdateBusy || target == null || !target.IsUpdateAvailable) return;

        IsUpdateBusy = true;
        try
        {
            var progress = new Progress<double>(pct =>
            {
                UpdateStatusText = $"Downloading {target.TagName}... {pct:F0}%";
            });

            var (currentExePath, stagedExePath) = await UpdateService.DownloadAndStageUpdateAsync(target, progress);
            UpdateStatusText = $"Applying {target.TagName} and restarting...";

            // Stop running miners before replacing executable / 교체 전 실행 중 마이너 안전 종료
            Cleanup();
            UpdateService.LaunchSelfReplaceScript(currentExePath, stagedExePath, Environment.ProcessId);
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update failed: {ex.Message}";
            if (silent)
            {
                AppAlertRaised?.Invoke("Update Failed", $"자동 업데이트 실패: {ex.Message}");
            }
            else
            {
                System.Windows.MessageBox.Show(
                    $"업데이트 적용 실패: {ex.Message}",
                    "Software Update",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    private void SetPendingUpdate(UpdateInfo? info)
    {
        _pendingUpdate = info;
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(CanApplyUpdate));
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnUserChangedGpuBackend(string backend)
    {
        string targetExe = backend == "Rigel"
            ? FindExistingOrDefaultMinerExe("rigel.exe")
            : FindExistingOrDefaultMinerExe("SRBMiner-MULTI.exe");

        _isSyncingGpuSelectors = true;
        try
        {
            RigelMiner.Config.ExecutablePath = targetExe;
            RefreshAvailableGpuPresets(backend);

            var matching = AvailableGpuPresets.FirstOrDefault(p =>
                p.Algorithm.Equals(RigelMiner.Config.Algorithm, StringComparison.OrdinalIgnoreCase));
            var chosen = matching ?? AvailableGpuPresets.FirstOrDefault();
            if (chosen != null)
            {
                _selectedGpuPreset = chosen;
                OnPropertyChanged(nameof(SelectedGpuPreset));
                ApplyGpuPreset(chosen, targetExe);
            }
        }
        finally
        {
            _isSyncingGpuSelectors = false;
        }
    }

    private void RefreshAvailableGpuPresets(string backend)
    {
        AvailableGpuPresets.Clear();
        foreach (var preset in AllGpuPresets.Where(p => p.Backend == backend))
        {
            AvailableGpuPresets.Add(preset);
        }
    }

    private void SyncGpuSelectorsFromConfig()
    {
        if (_isSyncingGpuSelectors) return;
        _isSyncingGpuSelectors = true;
        try
        {
            string backend = RigelMiner.Config.IsSrbMiner ? "SRBMiner-MULTI" : "Rigel";
            if (_selectedGpuBackend != backend)
            {
                _selectedGpuBackend = backend;
                OnPropertyChanged(nameof(SelectedGpuBackend));
                OnPropertyChanged(nameof(DownloadGpuMinerButtonText));
            }

            RefreshAvailableGpuPresets(backend);
            var matched = AvailableGpuPresets.FirstOrDefault(p =>
                p.Algorithm.Equals((RigelMiner.Config.Algorithm ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));
            _selectedGpuPreset = matched;
            OnPropertyChanged(nameof(SelectedGpuPreset));
        }
        finally
        {
            _isSyncingGpuSelectors = false;
        }
    }

    private void ApplyGpuPreset(GpuAlgorithmPreset preset, string exePath)
    {
        RigelMiner.Config.ExecutablePath = exePath;
        RigelMiner.Config.Algorithm = preset.Algorithm;
        RigelMiner.Config.PoolUrl = preset.PoolUrl;
        RigelMiner.Config.ExtraArguments = preset.DefaultExtraArgs;
    }

    private static string FindExistingOrDefaultMinerExe(string exeFileName)
    {
        string minersDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Miners");
        string directPath = Path.Combine(minersDir, exeFileName);
        if (File.Exists(directPath)) return directPath;

        if (Directory.Exists(minersDir))
        {
            var found = Directory.GetFiles(minersDir, exeFileName, SearchOption.AllDirectories).FirstOrDefault();
            if (!string.IsNullOrEmpty(found)) return found;
        }
        return directPath;
    }

    private static GpuAlgorithmPreset SelectBestSrbPreset(List<(int Index, string Name, int VramMiB)> usableGpus)
    {
        bool allRtx4GbPlus = usableGpus.Count > 0 &&
            usableGpus.All(g => g.Name.Contains("RTX", StringComparison.OrdinalIgnoreCase) && g.VramMiB >= 3800);
        string targetAlgo = allRtx4GbPlus ? "pearlhash" : "quantus";
        return AllGpuPresets.First(p => p.Backend == "SRBMiner-MULTI" && p.Algorithm == targetAlgo);
    }

    private static GpuAlgorithmPreset? SelectBestRigelPreset(List<(int Index, string Name, int VramMiB)> gpus)
    {
        var usable4Gb = gpus.Where(g => g.VramMiB >= 3800).ToList();
        if (usable4Gb.Count == 0) return null;

        bool all8GbPlus = usable4Gb.All(g => g.VramMiB >= 7500);
        string targetAlgo = all8GbPlus ? "octopus" : "autolykos2";
        return AllGpuPresets.First(p => p.Backend == "Rigel" && p.Algorithm == targetAlgo);
    }

    private static readonly string[] DeprecatedGpuAlgorithms =
        ["nexapow", "xelishash", "xelishashv2", "xelishashv3", "karlsenhash", "karlsenhashv2"];

    private static bool IsDeprecatedGpuConfig(MinerConfig config)
    {
        string algo = (config.Algorithm ?? string.Empty).Trim();
        string pool = (config.PoolUrl ?? string.Empty).Trim();
        return DeprecatedGpuAlgorithms.Any(d =>
            algo.Equals(d, StringComparison.OrdinalIgnoreCase) ||
            pool.Contains(d, StringComparison.OrdinalIgnoreCase));
    }

    // Migrate deprecated GPU algorithms automatically on startup (auto-downloading SRBMiner if missing)
    // 시작 시 폐지된 GPU 알고리즘 감지 시 SRBMiner 자동 설치 및 최고 수익 알고리즘 전환
    private async Task MigrateDeprecatedGpuConfigOnStartupAsync()
    {
        if (!IsDeprecatedGpuConfig(RigelMiner.Config)) return;

        var allGpus = await Task.Run(DetectNvidiaGpus);
        var usableSrbGpus = allGpus.Where(g => g.VramMiB >= 2000).ToList();
        string srbExe = FindExistingOrDefaultMinerExe("SRBMiner-MULTI.exe");

        if (File.Exists(srbExe))
        {
            if (usableSrbGpus.Count > 0)
            {
                var best = SelectBestSrbPreset(usableSrbGpus);
                ApplyGpuPreset(best, srbExe);
                if (usableSrbGpus.Count < allGpus.Count)
                {
                    RigelMiner.Config.ExtraArguments += $" --gpu-id {string.Join(",", usableSrbGpus.Select(g => g.Index))}";
                }
                RigelMiner.Config.Enabled = true;
                UpdateStatusText = $"Auto-migrated deprecated GPU config -> SRBMiner ({best.Algorithm})";
            }
            else
            {
                RigelMiner.Config.Enabled = false;
                UpdateStatusText = "No >=2GB NVIDIA GPU found; GPU mining disabled.";
            }
            SaveConfig(showNotification: false);
            SyncGpuSelectorsFromConfig();
            return;
        }

        if (IsUpdateBusy) return;
        IsUpdateBusy = true;
        UpdateStatusText = "Deprecated GPU algorithm detected - auto-downloading SRBMiner-MULTI...";
        try
        {
            string minersDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Miners");
            var progress = new Progress<double>(pct =>
            {
                UpdateStatusText = $"Auto-downloading SRBMiner-MULTI... {pct:F0}%";
            });

            var (installedExe, tagName) = await UpdateService.DownloadAndInstallSrbMinerAsync(minersDir, progress);
            if (usableSrbGpus.Count > 0)
            {
                var best = SelectBestSrbPreset(usableSrbGpus);
                ApplyGpuPreset(best, installedExe);
                if (usableSrbGpus.Count < allGpus.Count)
                {
                    RigelMiner.Config.ExtraArguments += $" --gpu-id {string.Join(",", usableSrbGpus.Select(g => g.Index))}";
                }
                RigelMiner.Config.Enabled = true;
                UpdateStatusText = $"SRBMiner-MULTI {tagName} auto-installed -> {best.Algorithm}";
                AppAlertRaised?.Invoke("GPU Miner Migrated", $"폐지된 알고리즘을 감지해 SRBMiner-MULTI {tagName}({best.Algorithm})로 자동 전환됨.");
            }
            else
            {
                RigelMiner.Config.ExecutablePath = installedExe;
                RigelMiner.Config.Enabled = false;
                UpdateStatusText = $"SRBMiner-MULTI {tagName} installed (no >=2GB GPU detected)";
            }

            SaveConfig(showNotification: false);
            SyncGpuSelectorsFromConfig();
        }
        catch (Exception ex)
        {
            string rigelExe = FindExistingOrDefaultMinerExe("rigel.exe");
            var rigelPreset = File.Exists(rigelExe) ? SelectBestRigelPreset(allGpus) : null;
            if (rigelPreset != null)
            {
                ApplyGpuPreset(rigelPreset, rigelExe);
                var usable4Gb = allGpus.Where(g => g.VramMiB >= 3800).ToList();
                if (usable4Gb.Count < allGpus.Count)
                {
                    RigelMiner.Config.ExtraArguments = SetRigelOptionValue(RigelMiner.Config.ExtraArguments, "-d", @"(?:-d|--devices)", string.Join(",", usable4Gb.Select(g => g.Index)));
                }
                RigelMiner.Config.Enabled = true;
                SaveConfig(showNotification: false);
                SyncGpuSelectorsFromConfig();
                UpdateStatusText = $"SRBMiner auto-download failed ({ex.Message}); fallback -> Rigel ({rigelPreset.Algorithm})";
                AppAlertRaised?.Invoke("GPU Fallback Active", $"SRBMiner 자동 다운로드 실패로 Rigel({rigelPreset.Algorithm})로 임시 전환됨.");
            }
            else
            {
                UpdateStatusText = $"Auto-migration failed: {ex.Message}";
                AppAlertRaised?.Invoke("SRBMiner Needed", ex.Message);
            }
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    private async Task DownloadSelectedGpuMinerAsync()
    {
        if (IsUpdateBusy) return;

        string backend = SelectedGpuBackend;
        bool wasRunning = RigelMiner.Status == "Running";
        if (wasRunning)
        {
            RigelMiner.StopCommand.Execute(null);
            await Task.Delay(400);
        }

        IsUpdateBusy = true;
        UpdateStatusText = $"Checking {backend} latest release on GitHub...";
        try
        {
            string minersDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Miners");
            var progress = new Progress<double>(pct =>
            {
                UpdateStatusText = $"Downloading {backend}... {pct:F0}%";
            });

            var (exePath, tagName) = backend == "Rigel"
                ? await UpdateService.DownloadAndInstallRigelAsync(minersDir, progress)
                : await UpdateService.DownloadAndInstallSrbMinerAsync(minersDir, progress);

            var gpus = await Task.Run(DetectNvidiaGpus);
            GpuAlgorithmPreset chosenPreset;
            if (backend == "Rigel")
            {
                chosenPreset = SelectBestRigelPreset(gpus)
                    ?? AllGpuPresets.First(p => p.Backend == "Rigel");
            }
            else
            {
                var usableSrb = gpus.Where(g => g.VramMiB >= 2000).ToList();
                chosenPreset = SelectBestSrbPreset(usableSrb);
            }

            string currentAlgo = (RigelMiner.Config.Algorithm ?? string.Empty).Trim();
            bool needApplyPreset = string.IsNullOrEmpty(currentAlgo)
                || IsDeprecatedGpuConfig(RigelMiner.Config)
                || !AllGpuPresets.Any(p => p.Backend == backend && p.Algorithm.Equals(currentAlgo, StringComparison.OrdinalIgnoreCase));

            if (needApplyPreset)
            {
                ApplyGpuPreset(chosenPreset, exePath);
            }
            else
            {
                RigelMiner.Config.ExecutablePath = exePath;
            }
            RigelMiner.Config.Enabled = true;

            SaveConfig(showNotification: false);
            SyncGpuSelectorsFromConfig();

            UpdateStatusText = $"{backend} {tagName} installed & configured ({RigelMiner.Config.Algorithm})";

            if (wasRunning)
            {
                var res = System.Windows.MessageBox.Show(
                    $"{backend} ({tagName}) 설치 및 설정({RigelMiner.Config.Algorithm}) 완료!\n\n지금 GPU 채굴을 다시 시작할까요?",
                    "GPU Miner Installed",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (res == MessageBoxResult.Yes && RigelMiner.StartCommand.CanExecute(null))
                {
                    RigelMiner.StartCommand.Execute(null);
                }
            }
            else
            {
                System.Windows.MessageBox.Show(
                    $"{backend} ({tagName}) 설치 및 설정({RigelMiner.Config.Algorithm}) 완료!\n\n경로: {exePath}",
                    "GPU Miner Installed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"{backend} download failed: {ex.Message}";
            System.Windows.MessageBox.Show(
                $"{backend} 다운로드 실패:\n{ex.Message}",
                "Download GPU Miner",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    private async Task LoadStartupTaskStatusAsync()
    {
        try
        {
            bool isRegistered = await Task.Run(AdminHelper.IsStartupTaskRegistered);
            if (!_isAutoStartAdminTouched && _isAutoStartAdminEnabled != isRegistered)
            {
                // Update backing field directly to avoid triggering SetStartupTask / SetStartupTask 중복 호출 방지
                _isAutoStartAdminEnabled = isRegistered;
                OnPropertyChanged(nameof(IsAutoStartAdminEnabled));
            }
        }
        catch { /* Ignore startup task query failures */ }
    }

    private static string ResolvePreferredGpuMinerPath()
    {
        string minersDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Miners");
        string srbPath = Path.Combine(minersDir, "SRBMiner-MULTI.exe");
        if (File.Exists(srbPath)) return srbPath;

        if (Directory.Exists(minersDir))
        {
            var foundSrb = Directory.GetFiles(minersDir, "SRBMiner-MULTI.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (!string.IsNullOrEmpty(foundSrb)) return foundSrb;
        }
        return Path.Combine(minersDir, "rigel.exe");
    }

    private void CleanupZombieMiners()
    {
        try
        {
            string minerDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Miners");
            if (XmrigMiner?.Status != "Running")
            {
                ProcessManager.KillProcessByPath("xmrig", minerDir);
            }
            if (RigelMiner?.Status != "Running")
            {
                ProcessManager.KillProcessByPath("rigel", minerDir);
                ProcessManager.KillProcessByPath("SRBMiner-MULTI", minerDir);
            }
        }
        catch { /* Ignore */ }
    }

    // Stealth Status Logic
    private string _stealthStatusText = "Status: Idle";
    public string StealthStatusText
    {
        get => _stealthStatusText;
        set { _stealthStatusText = value; OnPropertyChanged(); }
    }

    private void UpdateStealthStatus()
    {
        bool isC = XmrigMiner.Status == "Running";
        bool isG = RigelMiner.Status == "Running";
        bool hasWarn = XmrigMiner.HasHealthWarning || RigelMiner.HasHealthWarning;
        string warnSuffix = hasWarn ? " (!)" : string.Empty;

        if (isC && isG) StealthStatusText = $"Status: Run C+G{warnSuffix}";
        else if (isC) StealthStatusText = $"Status: Run C{warnSuffix}";
        else if (isG) StealthStatusText = $"Status: Run G{warnSuffix}";
        else StealthStatusText = $"Status: Idle{warnSuffix}";
    }

    private void IdleTimer_Tick(object? sender, EventArgs e)
    {
        _healthTickCounter++;
        if (_healthTickCounter >= 10)
        {
            _healthTickCounter = 0;
            XmrigMiner.EvaluateHealth();
            RigelMiner.EvaluateHealth();
        }

        if (!IsIdleMiningEnabled && !IsKeepAwakeEnabled)
        {
            CurrentIdleSeconds = 0;
            _virtualIdleAccumulator = 0;
            return;
        }

        double currentSystemIdle = Services.IdleDetector.GetIdleTimeSeconds();

        // 1. Detect Reset
        if (currentSystemIdle < _lastSystemIdleTime)
        {
            // System idle timer reset! Was it us?
            if (_justJiggled)
            {
                // It was us! Preserve the time we had accumulated
                _virtualIdleAccumulator += _lastSystemIdleTime;
            }
            else
            {
                // It was the user! Real reset.
                _virtualIdleAccumulator = 0;
            }
        }
        
        // 2. Clear Jiggle Flag (consumed)
        _justJiggled = false;
        
        // 3. Update Last Idle
        _lastSystemIdleTime = currentSystemIdle;

        // 4. Calculate Total (Virtual) Idle Time
        // The accumulator holds previous chunks of time that were interrupted by our jiggles.
        // currentSystemIdle is the time since the LAST reset (which might be our jiggle).
        CurrentIdleSeconds = currentSystemIdle + _virtualIdleAccumulator;

        // --- Mining Logic ---
        if (IsIdleMiningEnabled)
        {
            double StartThreshold = (double)IdleMiningStartDelay;
            const double StopThreshold = 1.0;

            if (CurrentIdleSeconds >= StartThreshold)
            {
                if (XmrigMiner.Status == "Stopped" && XmrigMiner.Config.Enabled && XmrigMiner.CanAutoRestart) XmrigMiner.StartCommand.Execute(null);
                if (RigelMiner.Status == "Stopped" && RigelMiner.Config.Enabled && RigelMiner.CanAutoRestart) RigelMiner.StartCommand.Execute(null);
            }
            else if (CurrentIdleSeconds < StopThreshold)
            {
                // Only stop if it's a REAL user action (accumulator is 0 means fresh start or user reset)
                // Actually, if CurrentIdleSeconds < 1, it implies accumulator is 0 AND system idle is < 1.
                if (XmrigMiner.Status == "Running") XmrigMiner.StopCommand.Execute(null);
                if (RigelMiner.Status == "Running") RigelMiner.StopCommand.Execute(null);
            }
        }

        // --- Keep Awake Logic ---
        if (IsKeepAwakeEnabled)
        {
            // Jiggle every Interval seconds
            // We use CurrentIdleSeconds to ensure we jiggle based on total inactivity
            // But to avoid drift or double jiggling, we can check if (CurrentIdle % Interval) is small,
            // OR simply keep track of 'last jiggle time'.
            // Simpler approach: If system idle time is reaching the interval, jiggle.
            
            // However, since we reset system idle, we should check simply `currentSystemIdle`
            // If we don't jiggle, system puts PC to sleep.
            // So we must jiggle before system sleep timeout.
            // User sets Interval. Let's strictly follow it.
            
            // To prevent integer precision issues with Modulo on doubles, we use a small epsilon window
            // But simpler: just track time since last action? 
            // Actually, we rely on the OS idle timer. We just need to ensure it never exceeds Interval.
            
            if (currentSystemIdle >= KeepAwakeInterval)
            {
                // Perform Jiggle - Make it visible as requested
                _justJiggled = true;
                
                // Run on background thread to avoid blocking UI during delay
                Task.Run(async () => 
                {
                    try
                    {
                        // [Korea] Intense Jiggle: 10px로 이동 거리 확대 & 쉐이킷(Shake) 동작
                        // Right -> Left -> Right -> Left (확실한 깨우기)
                        uint move = 10;
                        uint moveBack = unchecked((uint)-10);
                        
                        for (int i = 0; i < 2; i++)
                        {
                            mouse_event(MOUSEEVENTF_MOVE, move, 0, 0, 0);
                            await Task.Delay(50);
                            mouse_event(MOUSEEVENTF_MOVE, moveBack, 0, 0, 0);
                            await Task.Delay(50);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Ignore any errors in background task
                        System.Diagnostics.Debug.WriteLine($"Jiggle failed: {ex.Message}");
                    }
                });
            }
            
            // Visualization Update
            double timeRemaining = KeepAwakeInterval - currentSystemIdle;
            if (timeRemaining < 0) timeRemaining = 0;
            TimeUntilNextJiggle = timeRemaining;
        }
        else
        {
             TimeUntilNextJiggle = 0;
        }
    }

    private async Task AutoConfigureAsync()
    {
        if (IsUpdateBusy) return;
        IsUpdateBusy = true;
        try
        {
            // Fill empty fields with defaults so new PCs work in one click / 빈 설정에서도 기본값 자동 보완
            ApplyFactoryDefaults(overwrite: false);
            XmrigMiner.Config.Enabled = true;

            // 1. Find Executables
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string minersDir = Path.Combine(baseDir, "Miners");

            if (Directory.Exists(minersDir))
            {
                var xmrigExe = Directory.GetFiles(minersDir, "xmrig.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(xmrigExe)) XmrigMiner.Config.ExecutablePath = xmrigExe;
            }

            // 2. CPU & RAM Optimization
            int coreCount = Environment.ProcessorCount;
            int threads = Math.Max(1, (int)(coreCount * 0.75));
            if (!XmrigMiner.Config.ExtraArguments.Contains("--cpu-max-threads-hint", StringComparison.OrdinalIgnoreCase))
            {
                XmrigMiner.Config.ExtraArguments = $"{XmrigMiner.Config.ExtraArguments} --cpu-max-threads-hint={threads * 100 / coreCount}".Trim();
            }

            double totalRamGb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0);
            string randomXMode = (totalRamGb > 0 && totalRamGb < 6.0) ? "light" : "fast";
            XmrigMiner.Config.ExtraArguments = SetRandomXMode(XmrigMiner.Config.ExtraArguments, randomXMode);

            // 2.5 Normalize Worker Suffixes
            if (!string.IsNullOrWhiteSpace(XmrigMiner.Config.WalletAddress))
            {
                XmrigMiner.Config.WalletAddress = NormalizeWalletWorker(XmrigMiner.Config.WalletAddress, WorkerIdentity.CpuSuffix);
            }
            if (!string.IsNullOrWhiteSpace(RigelMiner.Config.WalletAddress))
            {
                RigelMiner.Config.WalletAddress = NormalizeWalletWorker(RigelMiner.Config.WalletAddress, WorkerIdentity.GpuSuffix);
            }

            // 3. Multi-GPU NVIDIA & Profit-Optimal Auto Configuration
            var gpus = await Task.Run(DetectNvidiaGpus);
            var usableSrbGpus = gpus.Where(g => g.VramMiB >= 2000).ToList();
            string gpuSummary;

            if (usableSrbGpus.Count == 0)
            {
                RigelMiner.Config.Enabled = false;
                gpuSummary = gpus.Count > 0
                    ? $"Disabled ({gpus.Count} GPU(s) detected, all < 2GB VRAM)"
                    : "Disabled (No NVIDIA GPU detected)";
            }
            else
            {
                string srbExe = FindExistingOrDefaultMinerExe("SRBMiner-MULTI.exe");
                string? srbDownloadWarning = null;

                if (!File.Exists(srbExe))
                {
                    try
                    {
                        UpdateStatusText = "Auto-downloading SRBMiner-MULTI for GPU configuration...";
                        var progress = new Progress<double>(pct =>
                        {
                            UpdateStatusText = $"Downloading SRBMiner-MULTI... {pct:F0}%";
                        });
                        var (downloadedExe, tagName) = await UpdateService.DownloadAndInstallSrbMinerAsync(minersDir, progress);
                        srbExe = downloadedExe;
                        UpdateStatusText = $"SRBMiner-MULTI {tagName} installed";
                    }
                    catch (Exception dlEx)
                    {
                        srbDownloadWarning = dlEx.Message;
                    }
                }

                if (File.Exists(srbExe))
                {
                    var bestSrb = SelectBestSrbPreset(usableSrbGpus);
                    ApplyGpuPreset(bestSrb, srbExe);
                    if (usableSrbGpus.Count < gpus.Count)
                    {
                        RigelMiner.Config.ExtraArguments += $" --gpu-id {string.Join(",", usableSrbGpus.Select(g => g.Index))}";
                    }
                    RigelMiner.Config.Enabled = true;

                    string gpuLines = string.Join("\n  ", usableSrbGpus.Select(g => $"GPU#{g.Index}: {g.Name} ({g.VramMiB} MiB)"));
                    gpuSummary = $"Enabled ({usableSrbGpus.Count}/{gpus.Count} usable, SRBMiner / {bestSrb.Algorithm})\n  {gpuLines}";
                }
                else
                {
                    string rigelExe = FindExistingOrDefaultMinerExe("rigel.exe");
                    var rigelPreset = File.Exists(rigelExe) ? SelectBestRigelPreset(gpus) : null;
                    if (rigelPreset != null)
                    {
                        var usable4Gb = gpus.Where(g => g.VramMiB >= 3800).ToList();
                        ApplyGpuPreset(rigelPreset, rigelExe);
                        if (usable4Gb.Count < gpus.Count)
                        {
                            RigelMiner.Config.ExtraArguments = SetRigelOptionValue(RigelMiner.Config.ExtraArguments, "-d", @"(?:-d|--devices)", string.Join(",", usable4Gb.Select(g => g.Index)));
                        }
                        RigelMiner.Config.Enabled = true;

                        string gpuLines = string.Join("\n  ", usable4Gb.Select(g => $"GPU#{g.Index}: {g.Name} ({g.VramMiB} MiB)"));
                        gpuSummary = $"Enabled ({usable4Gb.Count}/{gpus.Count} usable, Rigel fallback / {rigelPreset.Algorithm})\n  {gpuLines}\n  (※ SRBMiner 자동 설치 실패: {srbDownloadWarning})";
                    }
                    else
                    {
                        RigelMiner.Config.Enabled = false;
                        gpuSummary = $"Disabled (SRBMiner 필요 / 자동 다운로드 실패: {srbDownloadWarning})";
                    }
                }
            }

            SaveConfig(showNotification: false);
            SyncGpuSelectorsFromConfig();
            string ramText = totalRamGb > 0 ? $"{totalRamGb:F1} GB" : "Unknown";
            string autoConfigSummary =
                $"Auto-configuration completed!\n" +
                $"RAM: {ramText} (RandomX mode: {randomXMode})\n" +
                $"CPU Hint: {threads} / {coreCount} threads\n" +
                $"GPU: {gpuSummary}\n" +
                $"Workers: .{WorkerIdentity.WorkerBaseName}_CPU / _GPU";
            NotifySettingsSavedAndPromptRestart(autoConfigSummary, "Auto Configure");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Auto-configuration failed: {ex.Message}");
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    private void ApplyFactoryDefaults(bool overwrite)
    {
        if (overwrite || string.IsNullOrWhiteSpace(XmrigMiner.Config.Algorithm))
            XmrigMiner.Config.Algorithm = "rx";
        if (overwrite || string.IsNullOrWhiteSpace(XmrigMiner.Config.PoolUrl))
            XmrigMiner.Config.PoolUrl = "stratum+ssl://rx-asia.unmineable.com:443";
        if (overwrite || string.IsNullOrWhiteSpace(XmrigMiner.Config.WalletAddress))
            XmrigMiner.Config.WalletAddress = "ALGO:Y3NPRE7TTC4G2HNKCOTMH5YRVB2OXOWLA4GJYWNGHTNKD7FYMJJL7MJSNA.unmineable_worker_dft_dt_cpu";
        if (overwrite || string.IsNullOrWhiteSpace(XmrigMiner.Config.ExtraArguments))
            XmrigMiner.Config.ExtraArguments = "--cpu-priority 0 --huge-pages-jit --randomx-mode=fast --randomx-wrmsr --randomx-rdmsr --print-time=60 --keepalive=true";
        if (overwrite)
            XmrigMiner.Config.Enabled = true;

        string preferredGpuExe = ResolvePreferredGpuMinerPath();
        if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.ExecutablePath))
            RigelMiner.Config.ExecutablePath = preferredGpuExe;

        if (RigelMiner.Config.IsSrbMiner)
        {
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.Algorithm))
                RigelMiner.Config.Algorithm = "quantus";
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.PoolUrl))
                RigelMiner.Config.PoolUrl = "stratum+ssl://quantus-asia.unmineable.com:443";
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.WalletAddress))
                RigelMiner.Config.WalletAddress = "ALGO:Y3NPRE7TTC4G2HNKCOTMH5YRVB2OXOWLA4GJYWNGHTNKD7FYMJJL7MJSNA.unmineable_worker_dft_DT_GPU";
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.ExtraArguments))
                RigelMiner.Config.ExtraArguments = "--disable-cpu --disable-worker-watchdog --gpu-off-temperature 90 --hashrate-report-interval 600 --log-file \"srbminer_quantus_log.txt\" --log-file-mode 1";
        }
        else
        {
            // Rigel Defaults (Updated with tc[80-90] and --fan-control 100 per user confirmation on 2026-11-25)
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.Algorithm))
                RigelMiner.Config.Algorithm = "nexapow";
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.PoolUrl))
                RigelMiner.Config.PoolUrl = "stratum+ssl://nexapow-asia.unmineable.com:443";
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.WalletAddress))
                RigelMiner.Config.WalletAddress = "ALGO:Y3NPRE7TTC4G2HNKCOTMH5YRVB2OXOWLA4GJYWNGHTNKD7FYMJJL7MJSNA.unmineable_worker_dft_DT_GPU";
            if (overwrite || string.IsNullOrWhiteSpace(RigelMiner.Config.ExtraArguments))
                RigelMiner.Config.ExtraArguments = "--no-strict-ssl --no-tui --stats-interval 60 --temp-limit tc[80-90]tm[105-115] --fan-control 100 --nexapow-small-lut on";
        }
        if (overwrite)
            RigelMiner.Config.Enabled = true;
    }

    private static bool HasWorkerSuffix(string wallet)
    {
        if (string.IsNullOrWhiteSpace(wallet)) return false;
        int hashIdx = wallet.IndexOf('#');
        string basePart = hashIdx >= 0 ? wallet[..hashIdx] : wallet;
        int colonIdx = basePart.IndexOf(':');
        return basePart.IndexOf('.', Math.Max(0, colonIdx + 1)) > 0;
    }

    // Worker part between the first '.' (after optional "COIN:") and the '#' referral / 지갑 문자열에서 워커명만 추출. 261208Pjg
    private static string? GetWorkerName(string? wallet)
    {
        if (string.IsNullOrWhiteSpace(wallet)) return null;
        int hashIdx = wallet.IndexOf('#');
        string basePart = hashIdx >= 0 ? wallet[..hashIdx] : wallet;
        int colonIdx = basePart.IndexOf(':');
        int dotIdx = basePart.IndexOf('.', Math.Max(0, colonIdx + 1));
        return dotIdx > 0 ? basePart[(dotIdx + 1)..].Trim() : null;
    }

    private static string NormalizeWalletWorker(string wallet, string suffix)
    {
        int hashIdx = wallet.IndexOf('#');
        string basePart = hashIdx >= 0 ? wallet[..hashIdx] : wallet;
        string refPart = hashIdx >= 0 ? wallet[hashIdx..] : string.Empty;

        int colonIdx = basePart.IndexOf(':');
        int dotIdx = basePart.IndexOf('.', Math.Max(0, colonIdx + 1));
        string cleanBase = dotIdx > 0 ? basePart[..dotIdx] : basePart;

        return $"{cleanBase.Trim()}{suffix}{refPart}";
    }

    private static string SetRandomXMode(string args, string mode)
    {
        const string pattern = @"--randomx-mode=\S+";
        string replacement = $"--randomx-mode={mode}";
        if (System.Text.RegularExpressions.Regex.IsMatch(args, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return System.Text.RegularExpressions.Regex.Replace(args, pattern, replacement, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        return string.IsNullOrWhiteSpace(args) ? replacement : $"{args.Trim()} {replacement}";
    }

    private static string SetRigelOptionValue(string args, string flagToken, string flagRegex, string? value)
    {
        string cleaned = System.Text.RegularExpressions.Regex.Replace(
            args ?? string.Empty,
            $@"(?:^|\s){flagRegex}(?:=|\s+)(?:""[^""]+""|\S+)",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s{2,}", " ");
        if (string.IsNullOrWhiteSpace(value)) return cleaned;

        string token = $"{flagToken} {value.Trim()}";
        return string.IsNullOrEmpty(cleaned) ? token : $"{cleaned} {token}";
    }

    private static List<(int Index, string Name, int VramMiB)> DetectNvidiaGpus()
    {
        var result = new List<(int Index, string Name, int VramMiB)>();

        // 1. Prefer nvidia-smi for multi-GPU index and exact VRAM > 4GB / 멀티 GPU 인덱스 및 4GB 이상 정확한 VRAM 조회를 위해 nvidia-smi 우선 사용
        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=index,name,memory.total --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc != null)
            {
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(4000);
                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                {
                    foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = line.Split(',');
                        if (parts.Length < 3) continue;

                        if (int.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int idx) &&
                            int.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int vramMiB))
                        {
                            result.Add((idx, parts[1].Trim(), vramMiB));
                        }
                    }

                    if (result.Count > 0) return result;
                }
            }
        }
        catch { /* Fallback to WMI */ }

        // 2. WMI Fallback
        if (OperatingSystem.IsWindows())
        {
            try
            {
                int idx = 0;
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController");
                foreach (var obj in searcher.Get())
                {
                    string name = obj["Name"]?.ToString() ?? string.Empty;
                    if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    {
                        int vramMiB = 0;
                        if (obj["AdapterRAM"] != null)
                        {
                            ulong bytes = Convert.ToUInt64(obj["AdapterRAM"], System.Globalization.CultureInfo.InvariantCulture);
                            vramMiB = (int)(bytes / (1024UL * 1024UL));
                        }
                        result.Add((idx++, name, vramMiB));
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WMI Error] {ex.Message}");
            }
        }

        return result;
    }

    private void ResetToBatchDefaults()
    {
        try
        {
            // 1. Apply Hardcoded Factory Defaults
            ApplyFactoryDefaults(overwrite: true);

            // 2. Try to find and apply local batch file settings (Override if exists)
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var batFiles = Directory.GetFiles(baseDir, "*.bat");

            if (batFiles.Length > 0)
            {
                foreach (var file in batFiles)
                {
                    string content = ReadAllTextSmart(file); // [Korea] 인코딩 자동 감지
                    
                    if (file.Contains("xmrig", StringComparison.OrdinalIgnoreCase))
                    {
                        var algo = ExtractArg(content, "-a");

                        var pool = ExtractArg(content, "-o");
                        var wallet = ExtractArg(content, "-u");

                        if (!string.IsNullOrEmpty(algo)) XmrigMiner.Config.Algorithm = algo;
                        if (!string.IsNullOrEmpty(pool)) XmrigMiner.Config.PoolUrl = pool;
                        if (!string.IsNullOrEmpty(wallet)) XmrigMiner.Config.WalletAddress = wallet;
                    }
                    else if (file.Contains("rigel", StringComparison.OrdinalIgnoreCase) ||
                             file.Contains("srbminer", StringComparison.OrdinalIgnoreCase))
                    {
                        var algo = ExtractArg(content, "--algorithm") ?? ExtractArg(content, "-a");
                        var pool = ExtractArg(content, "--pool") ?? ExtractArg(content, "-o");
                        var wallet = ExtractArg(content, "--wallet") ?? ExtractArg(content, "-u");
                        
                        if (!string.IsNullOrEmpty(algo)) RigelMiner.Config.Algorithm = algo;
                        if (!string.IsNullOrEmpty(pool)) RigelMiner.Config.PoolUrl = pool;
                        if (!string.IsNullOrEmpty(wallet)) RigelMiner.Config.WalletAddress = wallet;
                    }
                }
                SaveConfig(showNotification: false);
                NotifySettingsSavedAndPromptRestart("Settings reset to Factory Defaults + Local Batch Files.", "Reset Settings");
            }
            else
            {
                SaveConfig(showNotification: false);
                NotifySettingsSavedAndPromptRestart("Settings reset to Factory Defaults (No batch files found).", "Reset Settings");
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Failed to reset settings: {ex.Message}");
        }
    }

    private string? ExtractArg(string content, string flag)
    {
        int index = content.IndexOf(flag);
        if (index == -1) return null;
        
        int start = index + flag.Length;
        while (start < content.Length && char.IsWhiteSpace(content[start])) start++;
        
        int end = start;
        while (end < content.Length && !char.IsWhiteSpace(content[end])) end++;
        
        return content.Substring(start, end - start);
    }

    private AppConfig LoadConfig()
    {
        if (File.Exists(ConfigFile))
        {
            try
            {
                string json = File.ReadAllText(ConfigFile);
                var config = JsonSerializer.Deserialize<AppConfig>(json);
                if (config != null)
                {
                    // Apply global settings
                    IsIdleMiningEnabled = config.IsIdleMiningEnabled;

                    
                    IsKeepAwakeEnabled = config.IsKeepAwakeEnabled;
                    KeepAwakeInterval = config.KeepAwakeInterval;
                    IdleMiningStartDelay = config.IdleMiningStartDelay > 5 ? config.IdleMiningStartDelay : 60; // Validation

                    // Safety: Force Tray Start OFF due to visibility issues reported by user
                    IsStartInTrayEnabled = config.IsStartInTrayEnabled;
                    
                    IsStartInStealthEnabled = config.IsStartInStealthEnabled;
                    if (IsStartInStealthEnabled)
                    {
                        IsStealthMode = true;
                    }
                    IsAutoApplyUpdateOnError = config.IsAutoApplyUpdateOnError;
                    UpdateService.RestoreApiBlock(config.GitHubApiBlockedUntilUtc);

                    return config;
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Failed to load settings: {ex.Message}");
            }
        }
        return new AppConfig();
    }

    public void SaveConfig(bool showNotification = false)
    {
        var config = new AppConfig
        {
            Miners = new List<MinerConfig> { XmrigMiner.Config, RigelMiner.Config },


            IsIdleMiningEnabled = IsIdleMiningEnabled,
            IsKeepAwakeEnabled = IsKeepAwakeEnabled,
            KeepAwakeInterval = KeepAwakeInterval,
            IsStartInTrayEnabled = IsStartInTrayEnabled,
            IsStartInStealthEnabled = IsStartInStealthEnabled,
            IdleMiningStartDelay = IdleMiningStartDelay,
            IsAutoApplyUpdateOnError = IsAutoApplyUpdateOnError,
            GitHubApiBlockedUntilUtc = UpdateService.ApiRateLimitedUntilUtc
        };

        try
        {
            string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigFile, json);
            if (showNotification)
            {
                NotifySettingsSavedAndPromptRestart("설정이 저장되었습니다.", "Settings Saved");
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Failed to save settings: {ex.Message}");
        }
    }

    // Prompt to restart running miners when settings are saved / 설정 저장 시 실행 중인 채굴기 즉시 재시작 여부 확인
    private void NotifySettingsSavedAndPromptRestart(string headerMessage, string caption)
    {
        bool xmrigRunning = XmrigMiner.Status == "Running";
        bool rigelRunning = RigelMiner.Status == "Running";

        if (xmrigRunning || rigelRunning)
        {
            var result = System.Windows.MessageBox.Show(
                $"{headerMessage}\n\n" +
                "현재 채굴기가 실행 중입니다.\n" +
                "지금 채굴기를 재시작해 변경된 설정을 바로 적용할까요?\n" +
                "(※ Start in Tray / Start in Stealth 옵션은 다음 프로그램 실행 시 적용)",
                caption,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                _ = RestartRunningMinersAsync(xmrigRunning, rigelRunning);
            }
        }
        else
        {
            System.Windows.MessageBox.Show(
                $"{headerMessage}\n\n" +
                "변경된 채굴 설정은 다음 채굴 시작 시 자동 적용됩니다.\n" +
                "(※ Start in Tray / Start in Stealth 옵션은 다음 프로그램 실행 시 적용)",
                caption,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async Task RestartRunningMinersAsync(bool restartXmrig, bool restartRigel)
    {
        try
        {
            if (restartXmrig && XmrigMiner.Status == "Running")
            {
                XmrigMiner.StopCommand.Execute(null);
            }
            if (restartRigel && RigelMiner.Status == "Running")
            {
                RigelMiner.StopCommand.Execute(null);
            }

            // Wait briefly for miner process exit and GPU/log file handles release / 프로세스·파일 핸들 해제 대기
            await Task.Delay(500);

            if (restartXmrig && XmrigMiner.Config.Enabled && XmrigMiner.StartCommand.CanExecute(null))
            {
                XmrigMiner.StartCommand.Execute(null);
            }
            if (restartRigel && RigelMiner.Config.Enabled && RigelMiner.StartCommand.CanExecute(null))
            {
                RigelMiner.StartCommand.Execute(null);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RestartMiners Error] {ex.Message}");
        }
    }

    // Called from a background thread by UpdateService; marshal to UI thread so file writes never overlap SaveConfig.
    // UpdateService 백그라운드 스레드에서 호출됨 -> UI 스레드로 넘겨 SaveConfig와 파일 쓰기 충돌 방지. 261208Pjg
    private void OnGitHubApiRateLimited(DateTime untilUtc)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            PersistApiBlockToConfig(ConfigFile, untilUtc);
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            PersistApiBlockToConfig(ConfigFile, untilUtc);
            UpdateStatusText = $"GitHub API rate limited - API calls paused until {untilUtc.ToLocalTime():HH:mm}";
        });
    }

    // Updates only GitHubApiBlockedUntilUtc in settings.json, so unsaved UI edits are never written implicitly.
    // settings.json의 차단 시각 필드만 갱신 (저장 안 한 화면 편집값이 같이 저장되지 않도록 SaveConfig 미사용). 261208Pjg
    internal static void PersistApiBlockToConfig(string configPath, DateTime? untilUtc)
    {
        try
        {
            if (!File.Exists(configPath)) return;
            if (JsonNode.Parse(File.ReadAllText(configPath)) is not JsonObject root) return;
            root[nameof(AppConfig.GitHubApiBlockedUntilUtc)] = untilUtc.HasValue ? JsonValue.Create(untilUtc.Value) : null;
            File.WriteAllText(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* Best-effort: block still applies in memory for this run / 실패해도 현재 실행 중에는 메모리 차단 유지 */ }
    }

    public void Cleanup()
    {
        UpdateService.ApiRateLimited -= OnGitHubApiRateLimited;
        _idleTimer.Stop();
        _unmineableTimer.Stop();
        
        if (XmrigMiner.Status == "Running") XmrigMiner.StopCommand.Execute(null);
        if (RigelMiner.Status == "Running") RigelMiner.StopCommand.Execute(null);
    }

    private string ReadAllTextSmart(string path)
    {
        try 
        {
            // 1. Detect BOM
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                if (fs.Length >= 3)
                {
                    var bom = new byte[3];
                    fs.Read(bom, 0, 3);
                    
                    if (bom[0] == 0xef && bom[1] == 0xbb && bom[2] == 0xbf) 
                        return File.ReadAllText(path, Encoding.UTF8);
                }
            }

            // 2. Try CP949 (Korean) as default fallback for batch files
            // CodePage 949 requires System.Text.Encoding.CodePages package
            Encoding cp949 = Encoding.GetEncoding(949);
            return File.ReadAllText(path, cp949);
        }
        catch
        {
            // Fallback to strict UTF-8 or system default if 949 fails
            return File.ReadAllText(path); 
        }
    }


    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public record GpuAlgorithmPreset(
    string DisplayName,
    string Backend,
    string Algorithm,
    string PoolUrl,
    string DefaultExtraArgs);
