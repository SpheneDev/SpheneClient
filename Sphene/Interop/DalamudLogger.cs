using Dalamud.Plugin.Services;
using Sphene.SpheneConfiguration;
using Microsoft.Extensions.Logging;

namespace Sphene.Interop;

internal sealed class DalamudLogger : ILogger
{
    private readonly SpheneConfigService _SpheneConfigService;
    private readonly string _name;
    private readonly IPluginLog _pluginLog;
    private readonly bool _hasModifiedGameFiles;

    public DalamudLogger(string name, SpheneConfigService SpheneConfigService, IPluginLog pluginLog, bool hasModifiedGameFiles)
    {
        _name = name;
        _SpheneConfigService = SpheneConfigService;
        _pluginLog = pluginLog;
        _hasModifiedGameFiles = hasModifiedGameFiles;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => default!;

    public bool IsEnabled(LogLevel logLevel)
    {
        return (int)_SpheneConfigService.Current.LogLevel <= (int)logLevel;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        var renderedMessage = formatter(state, exception);
        var unsupported = _hasModifiedGameFiles ? "[UNSUPPORTED]" : string.Empty;
        var logMessage = $"{unsupported}[{_name}]{{{(int)logLevel}}} {renderedMessage}{(_hasModifiedGameFiles ? "." : string.Empty)}";

        DalamudPluginLogWriter.Write(_pluginLog, logLevel, logMessage, exception);
    }
}
