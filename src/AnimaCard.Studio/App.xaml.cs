using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using AnimaCard.Shared;

namespace AnimaCard.Studio;

public partial class App : Application
{
    private Mutex? _mutex;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        Log.StartSession(AppPaths.StudioLogFile, "AnimaCard (interfaz WPF)");
        HookGlobalErrors();

        _mutex = new Mutex(true, @"Local\AnimaCard.Studio.Instance", out bool created);
        if (!created)
        {
            Log.Write(AppPaths.StudioLogFile, "la interfaz ya estaba abierta: restaurando ventana existente");
            RestoreExistingStudioWindow();
            Shutdown(0);
            return;
        }

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
        main.Activate();
    }

    private static void RestoreExistingStudioWindow()
    {
        int currentPid = Environment.ProcessId;
        var studioPids = new HashSet<int>();
        foreach (var proc in Process.GetProcessesByName("AnimaCard.Studio"))
        {
            if (proc.Id != currentPid) studioPids.Add(proc.Id);
            proc.Dispose();
        }
        if (studioPids.Count == 0) return;

        var titleBuf = new System.Text.StringBuilder(128);
        IntPtr target = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (!studioPids.Contains((int)pid)) return true;

            titleBuf.Clear();
            GetWindowText(hWnd, titleBuf, titleBuf.Capacity);
            if (titleBuf.ToString() == "AnimaCard")
            {
                target = hWnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (target != IntPtr.Zero)
        {
            ShowWindow(target, IsIconic(target) ? 9 /* SW_RESTORE */ : 5 /* SW_SHOW */);
            BringWindowToTop(target);
            SetForegroundWindow(target);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Write(AppPaths.StudioLogFile, "interfaz WPF finalizada");
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
        // Garantiza el cierre total del proceso sin hilos zombi en segundo plano.
        Environment.Exit(0);
    }

    private void HookGlobalErrors()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Log.Error(AppPaths.StudioLogFile, "excepcion no controlada en UI", e.Exception);
            MessageBox.Show($"AnimaCard encontró un error:\n{e.Exception.Message}\n\nDetalle en {AppPaths.StudioLogFile}",
                "AnimaCard", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Error(AppPaths.StudioLogFile, "excepcion no controlada", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(AppPaths.StudioLogFile, "excepcion de tarea no observada", e.Exception);
            e.SetObserved();
        };
    }
}

