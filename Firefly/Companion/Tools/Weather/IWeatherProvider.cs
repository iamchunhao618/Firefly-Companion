using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Weather;

internal interface IWeatherProvider
{
    Task<string> GetWeatherJsonAsync(string location, int forecastDays, CancellationToken cancellationToken);
}
