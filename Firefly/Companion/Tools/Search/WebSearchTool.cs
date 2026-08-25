using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Search;

internal sealed class WebSearchTool : ICompanionTool, IDisposable
{
    private readonly ISearchProvider _provider;

    public WebSearchTool(ISearchProvider provider) => _provider = provider;

    public string Name => ToolNames.WebSearch;
    public string DisplayName => "联网搜索";
    public string Description => "查询新闻、最新版本、价格和其他实时公开网页信息。";
    public string DataDisclosure => "本次搜索词会发送给配置的 GLM Search 服务，搜索摘要会作为临时上下文发送给当前 LLM。";
    public bool RequiresPermission => true;

    public async Task<ToolResult> ExecuteAsync(ToolRequest request, CancellationToken cancellationToken)
    {
        string query = request.Arguments.TryGetValue("query", out string? value) ? value : string.Empty;
        SearchResponse response = await _provider.SearchAsync(query, cancellationToken);
        string payload = JsonSerializer.Serialize(new
        {
            query = response.Query,
            sources = response.Sources,
            timestamp = response.Timestamp
        });
        return new(Name, true, payload, null, DateTimeOffset.UtcNow, TimeSpan.Zero);
    }

    public void Dispose()
    {
        if (_provider is IDisposable disposable)
            disposable.Dispose();
    }
}
