using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Tvivo.Core;
using Tvivo.Infrastructure;
using Xunit;

namespace Tvivo.Infrastructure.Tests;

public sealed class CatalogReadBenchmark
{
    [Fact]
    public void Cached_catalog_read_path_benchmark()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("TVIVO_BENCH"), "1", StringComparison.Ordinal)) return;

        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        Assert.StartsWith("D:\\", tempRoot, StringComparison.OrdinalIgnoreCase);
        var outputPath = Environment.GetEnvironmentVariable("TVIVO_BENCH_OUT") ??
            @"D:\HCode\Tvivo-windows\.codex-jobs\perf\bench-result.txt";
        Assert.StartsWith("D:\\", Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase);
        var directory = Path.Combine(tempRoot, "tvivo-catalog-benchmark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "catalog.sqlite");

        try
        {
            using var repository = new SqliteCatalogRepository(databasePath);
            var account = new ProviderAccount("benchmark-account", new("http", "fixture.invalid", 8080), "benchmark");
            Seed(repository, account);
            var output = new StringBuilder();
            output.AppendLine("Offline cached catalog benchmark; synthetic data only.");
            output.AppendLine($"Database: {databasePath}");
            output.AppendLine("Each call and mode total: one warm-up, then median of five runs (milliseconds).");
            output.AppendLine("EXPLAIN QUERY PLAN: unavailable; SqliteCatalogRepository exposes neither executed SQL nor a query-plan hook.");

            var all = new List<(string Name, double Median)>();
            foreach (var mode in new[] { "MyTvivo", "Live", "Movies", "Series", "Home/ForYou" })
            {
                var calls = CallsForMode(repository, account, mode);
                output.AppendLine();
                output.AppendLine($"[{mode}]");
                var totalSamples = new List<double>();
                var perCall = calls.ToDictionary(call => call.Name, _ => new List<double>(), StringComparer.Ordinal);
                for (var run = -1; run < 5; run++)
                {
                    var total = Stopwatch.StartNew();
                    foreach (var call in calls)
                    {
                        var watch = Stopwatch.StartNew();
                        call.Read();
                        watch.Stop();
                        if (run >= 0) perCall[call.Name].Add(watch.Elapsed.TotalMilliseconds);
                    }
                    total.Stop();
                    if (run >= 0) totalSamples.Add(total.Elapsed.TotalMilliseconds);
                }
                foreach (var (name, samples) in perCall)
                {
                    var median = Median(samples);
                    output.AppendLine($"{name}: {median:F2} ms");
                    all.Add(($"{mode}/{name}", median));
                }
                var modeMedian = Median(totalSamples);
                output.AppendLine($"MODE TOTAL: {modeMedian:F2} ms");
                all.Add(($"{mode}/MODE TOTAL", modeMedian));
            }
            output.AppendLine();
            output.AppendLine("Six slowest measured calls/mode totals (plans unavailable as noted above):");
            foreach (var entry in all.OrderByDescending(item => item.Median).Take(6))
                output.AppendLine($"{entry.Name}: {entry.Median:F2} ms");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            File.WriteAllText(outputPath, output.ToString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static IReadOnlyList<(string Name, Action Read)> CallsForMode(
        SqliteCatalogRepository repository, ProviderAccount account, string mode)
    {
        var calls = new List<(string, Action)>();
        IReadOnlyList<Channel> moviePool = Array.Empty<Channel>();
        IReadOnlyList<Channel> seriesPool = Array.Empty<Channel>();
        void Add(string name, Action action) => calls.Add((name, action));
        void CategoryPrelude(CatalogItemType type)
        {
            Add($"{type}.category-descriptors", () => repository.GetCategoryShelfDescriptors(account, type));
            Add($"{type}.first-page", () => repository.GetChannels(account, null, type, limit: 99));
        }
        void PreviewReads(CatalogItemType type)
        {
            Add($"{type}.preview", () => repository.GetArtworkFirstPreview(account, null, type, 12));
            Add($"{type}.preview-count", () => repository.GetChannels(account, null, type, limit: 1));
        }
        void ContinueRead(CatalogItemType type) => Add($"{type}.continue-watching", () =>
        {
            if (type == CatalogItemType.Live) repository.GetRecentlyPlayed(account, type, limit: int.MaxValue);
            else repository.GetContinueWatching(account, type, limit: int.MaxValue);
        });
        void MyTvivoActivityReads(CatalogItemType type)
        {
            ContinueRead(type);
            Add($"{type}.recently-added", () => repository.GetRecentlyAdded(account, type, limit: int.MaxValue));
            Add($"{type}.favorites", () => repository.GetFavorites(account, type, limit: int.MaxValue));
            if (type != CatalogItemType.Live)
                Add($"{type}.watched", () => repository.GetWatched(account, type, limit: int.MaxValue));
        }
        void ModeActivityReads(CatalogItemType type)
        {
            ContinueRead(type);
            Add($"{type}.recently-added", () => repository.GetRecentlyAdded(account, type, limit: int.MaxValue));
            Add($"{type}.favorites", () => repository.GetFavorites(account, type, limit: int.MaxValue));
        }
        void SpotlightReads(CatalogItemType type)
        {
            Add($"Spotlight.{type}.recent-added-candidates", () =>
            {
                var pool = repository.GetSpotlightRecentlyAddedCandidates(account, type);
                if (type == CatalogItemType.Movie) moviePool = pool;
                else seriesPool = pool;
            });
        }
        void SpotlightSelection(SpotlightPageKind page)
        {
            Add("Spotlight.selection", () => SpotlightSelector.Select(page, account.AccountId,
                DateOnly.FromDateTime(DateTime.UtcNow), SpotlightSettings.Default,
                page == SpotlightPageKind.Series ? Array.Empty<SpotlightCandidate>() : moviePool.Select(SpotlightCandidate.FromChannel).ToArray(),
                page == SpotlightPageKind.Movies ? Array.Empty<SpotlightCandidate>() : seriesPool.Select(SpotlightCandidate.FromChannel).ToArray()));
        }

        switch (mode)
        {
            case "MyTvivo":
                foreach (var type in Enum.GetValues<CatalogItemType>()) MyTvivoActivityReads(type);
                SpotlightReads(CatalogItemType.Movie);
                SpotlightReads(CatalogItemType.Series);
                SpotlightSelection(SpotlightPageKind.ForYou);
                Add("Spotlight.Movie.groups", () => repository.GetGroups(account, CatalogItemType.Movie));
                Add("Spotlight.Series.groups", () => repository.GetGroups(account, CatalogItemType.Series));
                break;
            case "Live":
                CategoryPrelude(CatalogItemType.Live);
                ModeActivityReads(CatalogItemType.Live);
                PreviewReads(CatalogItemType.Live);
                break;
            case "Movies":
                CategoryPrelude(CatalogItemType.Movie);
                ModeActivityReads(CatalogItemType.Movie);
                PreviewReads(CatalogItemType.Movie);
                SpotlightReads(CatalogItemType.Movie);
                SpotlightSelection(SpotlightPageKind.Movies);
                Add("Spotlight.Movie.groups", () => repository.GetGroups(account, CatalogItemType.Movie));
                break;
            case "Series":
                CategoryPrelude(CatalogItemType.Series);
                ModeActivityReads(CatalogItemType.Series);
                PreviewReads(CatalogItemType.Series);
                SpotlightReads(CatalogItemType.Series);
                SpotlightSelection(SpotlightPageKind.Series);
                Add("Spotlight.Series.groups", () => repository.GetGroups(account, CatalogItemType.Series));
                break;
            case "Home/ForYou":
                foreach (var type in Enum.GetValues<CatalogItemType>()) MyTvivoActivityReads(type);
                SpotlightReads(CatalogItemType.Movie);
                SpotlightReads(CatalogItemType.Series);
                SpotlightSelection(SpotlightPageKind.ForYou);
                Add("Spotlight.Movie.groups", () => repository.GetGroups(account, CatalogItemType.Movie));
                Add("Spotlight.Series.groups", () => repository.GetGroups(account, CatalogItemType.Series));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mode));
        }
        return calls;
    }

    private static void Seed(SqliteCatalogRepository repository, ProviderAccount account)
    {
        SeedType(repository, account, CatalogItemType.Live, 15_000, 150);
        SeedType(repository, account, CatalogItemType.Movie, 40_000, 200);
        SeedType(repository, account, CatalogItemType.Series, 12_000, 150);

        var types = new[] { CatalogItemType.Live, CatalogItemType.Movie, CatalogItemType.Series };
        for (var index = 0; index < 90; index++)
        {
            var type = types[index % types.Length];
            var id = $"{type}-{index * 17:D6}";
            if (type == CatalogItemType.Movie)
                repository.SaveProgress(account, "movie", id, null, 12_000 + index * 100, 7_200_000, false);
            else if (type == CatalogItemType.Series)
                repository.SaveProgress(account, "episode", $"episode-{id}", id, 12_000 + index * 100, 2_400_000, false);
            repository.RecordVisit(account, type, id);
            if (index % 2 == 0) repository.AddFavorite(account, type, id);
            if (index % 5 == 0 && type == CatalogItemType.Movie)
                repository.SaveProgress(account, "movie", id, null, 0, 7_200_000, true);
            else if (index % 5 == 0 && type == CatalogItemType.Series)
            {
                var episodeId = $"episode-{id}";
                repository.RecordSeriesFinalEpisode(account, id, episodeId);
                repository.SaveProgress(account, "episode", episodeId, id, 0, 2_400_000, true);
            }
        }
    }

    private static void SeedType(SqliteCatalogRepository repository, ProviderAccount account,
        CatalogItemType type, int count, int categoryCount)
    {
        var groups = Enumerable.Range(0, categoryCount)
            .Select(index => new ChannelGroup(account.AccountId, $"{type}-category-{index:D3}",
                $"{type} Category {index:D3}", $"{type} Category {index:D3}", index)).ToArray();
        var languages = new[] { "English", "Arabic", "French", "Turkish", "Spanish" };
        var rows = new Channel[count];
        var epoch = DateTimeOffset.UtcNow.AddDays(-700);
        for (var index = 0; index < count; index++)
        {
            var category = index % categoryCount;
            var duplicate = index % 4 < 2;
            var titleNumber = duplicate ? index / 4 : index;
            var title = $"Studio {titleNumber % 1200:D4} - The Example {titleNumber % 700:D3} ({2010 + titleNumber % 16}) [1080p] ({languages[titleNumber % languages.Length]})";
            var metadata = new Dictionary<string, string>
            {
                ["year"] = (2010 + titleNumber % 16).ToString(),
                ["rating"] = (5.0 + titleNumber % 50 / 10.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture),
                ["genre"] = titleNumber % 2 == 0 ? "Drama" : "Action",
                ["plot"] = "Synthetic catalog benchmark description for query materialization.",
                ["language"] = languages[titleNumber % languages.Length],
            };
            var id = $"{type}-{index:D6}";
            var artwork = index % 3 == 0 ? new Uri($"https://fixture.invalid/{id}.jpg") : null;
            rows[index] = new Channel(account.AccountId, id, groups[category].Id, title, title,
                artwork, epoch.AddMinutes(index * 7), index,
                new(id, type switch { CatalogItemType.Live => StreamKind.Live, CatalogItemType.Movie => StreamKind.Movie, _ => StreamKind.Series },
                    type == CatalogItemType.Live ? "ts" : "mkv"), metadata);
        }
        repository.ReplaceSnapshot(account, type, groups, rows);
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var ordered = values.Order().ToArray();
        return ordered[ordered.Length / 2];
    }
}
