using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Resolve;

namespace CyDownloadRefresh.Core.Orchestration;

/// <summary>
/// 按根目标分别从已求解下载集切出各自的依赖闭包（`library_groups` 每个插件一组，互不污染）。
/// </summary>
public static class LibraryGroupPlanner
{
    /// <summary>
    /// 为 <paramref name="downloaded"/> 中的每个根目标构造 <see cref="LibraryGroupDraft"/>，
    /// 成员仅包含从该根沿 <c>Depends</c>/<c>Pre-Depends</c> 可达的节点，且按拓扑序编号。
    /// </summary>
    public static IReadOnlyList<LibraryGroupDraft> BuildDrafts(
        IReadOnlyList<ResolvedPackage> downloaded,
        IReadOnlyCollection<ResolvedPackage>? rootTargets = null,
        BasePackageProvider? baseProvider = null)
    {
        ArgumentNullException.ThrowIfNull(downloaded);

        var roots = (rootTargets is { Count: > 0 }
            ? rootTargets
            : downloaded.Where(p => p.IsTarget))
            .GroupBy(p => RowKey(p.Package), StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        if (roots.Count == 0 || downloaded.Count == 0)
            return [];

        var allRows = downloaded
            .Select(p => p.Package)
            .GroupBy(RowKey, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        var drafts = new List<LibraryGroupDraft>(roots.Count);
        foreach (var root in roots)
        {
            var reachable = CollectReachable(root.Package, allRows, baseProvider);
            var sorted = TopologicalSorter.Sort(reachable);
            var rootKey = RowKey(root.Package);

            var items = sorted.Ordered
                .Select((row, pos) => new LibraryGroupItem(
                    row.PackageId,
                    row.Version,
                    row.Architecture,
                    row.Repo,
                    string.Equals(RowKey(row), rootKey, StringComparison.Ordinal),
                    pos))
                .ToList();

            drafts.Add(new LibraryGroupDraft(
                root.PackageId,
                root.Version,
                items,
                root.Package.Name));
        }

        return drafts;
    }

    private static List<PackageRow> CollectReachable(
        PackageRow root,
        IReadOnlyList<PackageRow> pool,
        BasePackageProvider? baseProvider)
    {
        var visited = new Dictionary<string, PackageRow>(StringComparer.Ordinal);
        var queue = new Queue<PackageRow>();

        var rootKey = RowKey(root);
        visited[rootKey] = root;
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var clause in current.Dependencies().Clauses)
            {
                if (IsClauseSatisfiedByBase(clause, baseProvider))
                    continue;

                foreach (var alternative in clause.Alternatives)
                {
                    var match = pool.FirstOrDefault(candidate =>
                        candidate.Satisfies(alternative.Name, alternative.Constraint));
                    if (match is null) continue;

                    var matchKey = RowKey(match);
                    if (visited.TryAdd(matchKey, match))
                        queue.Enqueue(match);
                    break;
                }
            }
        }

        return [.. visited.Values];
    }

    private static bool IsClauseSatisfiedByBase(Deb.DependencyClause clause, BasePackageProvider? baseProvider)
    {
        if (baseProvider is null) return false;
        foreach (var alternative in clause.Alternatives)
        {
            if (baseProvider.IsSatisfied(alternative.Name, alternative.Constraint, out _))
                return true;
        }
        return false;
    }

    private static string RowKey(PackageRow package)
        => package.PackageId + "\u0000" + package.Version + "\u0000" + package.Architecture + "\u0000" + package.Repo;
}
