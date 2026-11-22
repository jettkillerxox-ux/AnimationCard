using AnimaCard.Engine;
using AnimaCard.Shared;

/// <summary>Aplicador de AnimaCard: overlay de animaciones sobre el escritorio, sin UI propia.</summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Un archivo por ejecucion: al abrir la aplicacion solo queda lo que pasa ahora.
        Log.StartSession(AppPaths.LogFile, "AnimaCard.Engine");
        HookGlobalErrors();

        using var mutex = new Mutex(true, @"Local\AnimaCard.Engine.Instance", out bool created);
        if (!created)
        {
            Log.Warn(AppPaths.LogFile, "ya hay un aplicador vivo; este proceso termina");
            return;
        }

        bool startHidden = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        Log.Write(AppPaths.LogFile, $"argumentos: {string.Join(' ', args)} · arranque oculto={startHidden}");

        try
        {
            using var app = new EngineApp();
            app.Run(startHidden);
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.LogFile, "ERROR FATAL en el aplicador", ex);
            throw;
        }
        finally
        {
            Log.Write(AppPaths.LogFile, "proceso del aplicador finalizado");
        }
    }

    /// <summary>Nada muere en silencio: toda excepcion no controlada queda en el registro.</summary>
    private static void HookGlobalErrors()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Error(AppPaths.LogFile, "excepcion no controlada", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(AppPaths.LogFile, "excepcion de tarea no observada", e.Exception);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            // Solo las que de verdad indican un problema: ruido util al depurar.
            if (e.Exception is IOException or UnauthorizedAccessException or OutOfMemoryException)
                Log.Error(AppPaths.LogFile, "excepcion (primera oportunidad)", e.Exception);
        };
    }
}
