using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Vision;

internal interface IVisionProvider
{
    Task<VisionProviderResponse> AnalyzeAsync(
        VisionAnalysisRequest request,
        CancellationToken cancellationToken);
}
