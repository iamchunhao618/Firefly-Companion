using Firefly.Companion.Tools.Calendar;
using Firefly.Companion.Tools.Search;
using Firefly.Companion.Tools.Time;
using Firefly.Companion.Tools.Weather;
using System;

namespace Firefly.Companion.Tools;

internal static class ToolFactory
{
    public static ToolCoordinator Create(CompanionSettings settings, string projectRoot)
    {
        ToolRegistry registry = new();
        registry.Register(new TimeTool());

        if (settings.SearchEnabled &&
            settings.IsSearchConfigured &&
            settings.SearchProvider.Equals("glm", StringComparison.OrdinalIgnoreCase))
        {
            ISearchProvider provider = new GlmSearchProvider(
                settings.SearchBaseUrl,
                settings.SearchApiKey,
                settings.SearchEngine,
                settings.SearchResultCount,
                TimeSpan.FromSeconds(settings.SearchTimeoutSeconds));
            registry.Register(new WebSearchTool(provider));
        }

        if (settings.CalendarEnabled &&
            settings.CalendarProvider.Equals("ics", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(settings.CalendarIcsPath))
        {
            registry.Register(new CalendarTool(new IcsCalendarProvider(settings.CalendarIcsPath)));
        }

        if (settings.WeatherEnabled && settings.WeatherProvider.Equals("open_meteo", StringComparison.OrdinalIgnoreCase))
        {
            IWeatherProvider provider = new OpenMeteoWeatherProvider(
                settings.WeatherGeocodingBaseUrl,
                settings.WeatherForecastBaseUrl,
                TimeSpan.FromSeconds(settings.WeatherTimeoutSeconds));
            registry.Register(new WeatherTool(provider, settings.WeatherDefaultLocation));
        }

        ToolPermissionStore permissions = new(settings.ToolPermissionsPath);
        ToolDiagnostics diagnostics = new(projectRoot);
        return new ToolCoordinator(registry, permissions, diagnostics);
    }
}
