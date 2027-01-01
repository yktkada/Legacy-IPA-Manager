using IdeviceGui.Services.Data;

namespace IdeviceGui.Services;

/// <summary>
/// 阶段 1 首屏快照（供 <see cref="StartupDatabasePrewarm"/> 后台预读与 <c>MainViewModel</c> 回退路径共用）。
/// </summary>
internal sealed record PrewarmStage1Snapshot(
    List<ScanRootRow> ScanRoots,
    Dictionary<string, int> RootNumbers,
    int TotalCount,
    bool TwoStage,
    List<PackageRow> Rows);

/// <summary>
/// 阶段 1 首屏取数统一入口（增-04）：避免 Services 反向引用 ViewModel 常量及两处查询逻辑漂移。
/// </summary>
internal static class LibraryStage1Loader
{
    public const int TwoStagePreloadThreshold = 500;
    public const int TwoStageInitialLimit = 200;

    public static PrewarmStage1Snapshot Load(AppDatabase db)
    {
        var roots = ScanRootStore.List(db).Where(r => r.Enabled).ToList();
        var numbers = roots.Count > 0
            ? ScanRootNumbers.Ensure(db, roots)
            : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var totalCount = PackageStore.CountAll(db);
        if (totalCount == 0)
            return new PrewarmStage1Snapshot(roots, numbers, 0, TwoStage: false, Rows: []);

        var useTwoStage = totalCount > TwoStagePreloadThreshold;
        var rows = useTwoStage
            ? PackageStore.LoadTopForLibrary(db, TwoStageInitialLimit)
            : PackageStore.LoadAllForLibrary(db);
        return new PrewarmStage1Snapshot(roots, numbers, totalCount, useTwoStage, rows);
    }
}
