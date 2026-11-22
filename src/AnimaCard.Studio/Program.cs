using AnimaCard.Shared;

namespace AnimaCard.Studio;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Un archivo por ejecucion: al abrir la interfaz solo queda lo que pasa ahora.
        Log.StartSession(AppPaths.StudioLogFile, "AnimaCard (interfaz)");
        HookGlobalErrors();

        using var mutex = new Mutex(true, @"Local\AnimaCard.Studio.Instance", out bool created);
        if (!created)
        {
            Log.Warn(AppPaths.StudioLogFile, "la interfaz ya estaba abierta");
            MessageBox.Show("AnimaCard ya está abierto.", "AnimaCard",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();

        try
        {
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.StudioLogFile, "ERROR FATAL en la interfaz", ex);
            throw;
        }
        finally
        {
            Log.Write(AppPaths.StudioLogFile, "interfaz finalizada");
        }
    }

    private static void HookGlobalErrors()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        Application.ThreadException += (_, e) =>
        {
            Log.Error(AppPaths.StudioLogFile, "excepcion no controlada en la interfaz", e.Exception);
            MessageBox.Show($"AnimaCard encontró un error:{Environment.NewLine}{e.Exception.Message}" +
                            $"{Environment.NewLine}{Environment.NewLine}Detalle en {AppPaths.StudioLogFile}",
                "AnimaCard", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
