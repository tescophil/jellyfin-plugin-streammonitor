using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor;

/// <summary>
/// Adds the script for the Live TV card on Jellyfin's dashboard to the web client's index.html while the card is
/// turned on, and takes it out when it is turned off. Runs at startup and when settings are saved.
/// </summary>
public partial class WebScript : IHostedService
{
    private readonly IApplicationPaths _paths;
    private readonly ILogger<WebScript> _logger;

    public WebScript(IApplicationPaths paths, ILogger<WebScript> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Apply();
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    /// <summary>Puts the script tag in the page, replacing an older version's, or only takes it out.</summary>
    internal static string Update(string html, string? version)
    {
        html = TagRegex().Replace(html, string.Empty);
        if (version is null)
        {
            return html;
        }

        var tag = $"<script data-streammonitor defer src=\"../StreamMonitor/dashboard.js?v={version}\"></script>";
        var bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd >= 0 ? html.Insert(bodyEnd, tag) : html + tag;
    }

    internal static void Write(string webPath, string? version, ILogger? logger)
    {
        var path = Path.Combine(webPath ?? string.Empty, "index.html");
        try
        {
            if (!File.Exists(path))
            {
                logger?.LogInformation("Stream Monitor: no web client at {Path}, so no Live TV card on the dashboard", path);
                return;
            }

            var html = File.ReadAllText(path);
            var updated = Update(html, version);
            if (updated != html)
            {
                File.WriteAllText(path, updated);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            logger?.LogWarning("Stream Monitor: could not write {Path} for the Live TV card on the dashboard: {Error}", path, ex.Message);
        }
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e) => Apply();

    private void Apply() => Write(
        _paths.WebPath,
        Plugin.Instance?.Configuration.DashboardCard == true ? typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "1" : null,
        _logger);

    [GeneratedRegex("<script data-streammonitor[^>]*></script>")]
    private static partial Regex TagRegex();
}
