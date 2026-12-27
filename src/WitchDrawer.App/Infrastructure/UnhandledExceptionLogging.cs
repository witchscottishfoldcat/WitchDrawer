using WitchDrawer.Core.Logging;

namespace WitchDrawer.App.Infrastructure;

/// <summary>
/// Records exceptions nobody handled. It never keeps the process alive: after an unknown
/// failure the state cannot be trusted, and this app moves user files.
/// </summary>
internal static class UnhandledExceptionLogging
{
    public static void Attach(FileAppLogger logger)
    {
        // Dispatcher and async void exceptions end up here too when nothing handles them.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => RecordCrash(logger, e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
            logger.Error(e.Exception, "Unobserved task exception.");
    }

    internal static void RecordCrash(FileAppLogger logger, object? exceptionObject)
    {
        var exception = exceptionObject as Exception
            ?? new InvalidOperationException($"Non-exception object thrown: {exceptionObject}");
        logger.Error(exception, "Unhandled exception; the application is closing.");
        // The process ends when this handler returns, so the queued entry must reach the disk
        // first. FlushAsync gives up after two seconds and never needs the calling thread.
        logger.FlushAsync().GetAwaiter().GetResult();
    }
}
