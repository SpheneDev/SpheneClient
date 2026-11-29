using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;

namespace Sphene.Interop;

internal static class DalamudPluginLogWriter
{
    public static void Write(IPluginLog pluginLog, LogLevel logLevel, string message, Exception? exception)
    {
        switch (logLevel)
        {
            case LogLevel.Trace:
            case LogLevel.Debug:
                if (exception == null) pluginLog.Debug(message);
                else pluginLog.Debug(exception, message);
                break;
            case LogLevel.Information:
                if (exception == null) pluginLog.Information(message);
                else pluginLog.Information(exception, message);
                break;
            case LogLevel.Warning:
                if (exception == null) pluginLog.Warning(message);
                else pluginLog.Warning(exception, message);
                break;
            case LogLevel.Error:
                if (exception == null) pluginLog.Error(message);
                else pluginLog.Error(exception, message);
                break;
            case LogLevel.Critical:
                if (exception == null) pluginLog.Fatal(message);
                else pluginLog.Fatal(exception, message);
                break;
            default:
                pluginLog.Write(Serilog.Events.LogEventLevel.Verbose, exception, message);
                break;
        }
    }
}
