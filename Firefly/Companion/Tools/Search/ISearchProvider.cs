using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools.Search;

internal sealed record SearchSource(
    string Title,
    string Summary,
    string Url,
    string? Site,
    string? PublishedAt);

internal sealed record SearchResponse(
    string Query,
    IReadOnlyList<SearchSource> Sources,
    DateTimeOffset Timestamp);

internal interface ISearchProvider
{
    Task<SearchResponse> SearchAsync(string query, CancellationToken cancellationToken);
}
