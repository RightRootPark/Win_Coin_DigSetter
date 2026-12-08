using System.Threading;
using System.Windows;
using EncryptionMinerControl.Views;
using EncryptionMinerControl.ViewModels;

namespace EncryptionMinerControl;

public partial class App : System.Windows.Application
{
    // Single-instance guard across all sessions (Global\) to prevent duplicate miner launches.
    // 스케줄러 자동시작 + 수동 실행 중복 기동 시 마이너 이중 실행 방지용 전역 Mutex. 261208Pjg
    private const string SingleInstanceMutexName = @"Global\EncryptionMinerControl_SingleInstance";

    // Handover wait (ms): covers RestartAsAdmin where the old instance is still shutting down.
    // 관리자 재시작 시 이전 인스턴스 종료 대기 시간 (ms). 261208Pjg
    private const int SingleInstanceWaitMs = 3000;

    private static Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (!TryAcquireSingleInstance())
        {
            System.Windows.MessageBox.Show(
                "EncryptionMinerControl이 이미 실행 중임.\n작업 표시줄 또는 트레이에서 기존 창을 확인하세요.",
                "EncryptionMinerControl",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(1);
            return;
        }

        // [Korea] CP949 인코딩 지원 (배치 파일 읽기용)
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        
        var mainWindow = new MainWindow();
        _mainViewModel = new MainViewModel();
        mainWindow.DataContext = _mainViewModel;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.Cleanup();
        ReleaseSingleInstance();
        base.OnExit(e);
    }

    private bool TryAcquireSingleInstance()
    {
        try
        {
            _singleInstanceMutex = new Mutex(false, SingleInstanceMutexName);
        }
        catch (UnauthorizedAccessException)
        {
            // Held by an instance with a different integrity level (elevated vs. not) -> treat as running.
            // 권한 수준이 다른 기존 인스턴스가 보유 중 -> 실행 중으로 간주. 261208Pjg
            return false;
        }

        try
        {
            _ownsSingleInstanceMutex = _singleInstanceMutex.WaitOne(SingleInstanceWaitMs);
        }
        catch (AbandonedMutexException)
        {
            // Previous instance crashed without releasing; ownership is now ours (zombie miners are cleaned on startup).
            // 이전 인스턴스 비정상 종료 -> 소유권 획득 (잔존 마이너는 기동 시 CleanupZombieMiners가 정리). 261208Pjg
            _ownsSingleInstanceMutex = true;
        }

        return _ownsSingleInstanceMutex;
    }

    private void ReleaseSingleInstance()
    {
        if (_singleInstanceMutex == null) return;
        try
        {
            if (_ownsSingleInstanceMutex) _singleInstanceMutex.ReleaseMutex();
        }
        catch (ApplicationException) { /* Not owned by this thread */ }
        finally
        {
            _ownsSingleInstanceMutex = false;
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
    }
}
