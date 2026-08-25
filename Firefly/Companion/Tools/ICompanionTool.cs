using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools;

internal interface ICompanionTool
{
    string Name { get; }
    string DisplayName { get; }
    string Description { get; }
    string DataDisclosure { get; }
    bool RequiresPermission { get; }

    Task<ToolResult> ExecuteAsync(ToolRequest request, CancellationToken cancellationToken);
}
