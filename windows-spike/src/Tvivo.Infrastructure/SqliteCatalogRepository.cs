using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Tvivo.Core;

namespace Tvivo.Infrastructure;

public sealed record CatalogPage(IReadOnlyList<Channel> Items, int TotalCount, DateTimeOffset? LatestAddedAt = null);
public sealed record CatalogCategoryMatchCount(string CategoryId, int MatchCount);
public sealed record CatalogCategoryShelfDescriptor(ChannelGroup Group, int TotalCount, DateTimeOffset? LatestAddedAt);
public enum PlaybackProgressState { Unwatched, InProgress, Finished }
public sealed record PlaybackProgress(string ItemId, PlaybackProgressState State, long ResumeMs, long? DurationMs);
public sealed record PlaybackProgressPresentation(bool IsVisible, double Value, string AutomationName)
{
    public static PlaybackProgressPresentation For(PlaybackProgress? progress)
    {
        if (progress?.State == PlaybackProgressState.Finished)
            return new(true, 100, "Watched");

        if (progress is { State: PlaybackProgressState.InProgress, ResumeMs: > 0, DurationMs: > 0 } inProgress)
        {
            var value = Math.Clamp(inProgress.ResumeMs * 100.0 / inProgress.DurationMs!.Value, 0, 100);
            return new(true, value, $"Watched {value:0}%");
        }

        return new(false, 0, "");
    }
}

public sealed class SqliteCatalogRepository : IDisposable
{
    private const int SchemaVersion = 20;
    private static readonly Regex EmptyBrackets = new(@"[\(\[][\s\-:|]*[\)\]]", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private readonly string _connectionString;
    private readonly Action<string, string, long, long>? _timing;

    public SqliteCatalogRepository(string? databasePath = null, Action<string, string, long, long>? timing = null)
    {
        _timing = timing;
        var started = Stopwatch.GetTimestamp();
        var step = started;
        void Mark(string phase, string operation = "repository")
        {
            var now = Stopwatch.GetTimestamp();
            timing?.Invoke(operation, phase, (long)Stopwatch.GetElapsedTime(started, now).TotalMilliseconds,
                (long)Stopwatch.GetElapsedTime(step, now).TotalMilliseconds);
            step = now;
        }
        databasePath ??= TvivoDataPaths.For("winui-catalog.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
        using var connection = Open();
        Mark("open");
        using (var parserVersion = connection.CreateCommand())
        {
            parserVersion.CommandText = "CREATE TABLE IF NOT EXISTS catalog_parser_versions(account_id TEXT NOT NULL,type TEXT NOT NULL,version INTEGER NOT NULL,PRIMARY KEY(account_id,type))";
            parserVersion.ExecuteNonQuery();
        }
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version != 0 && version != 8 && version != 9 && version != 10 && version != 11 && version != 12 && version != 13 && version != 14 && version != 15 && version != 16 && version != 17 && version != 18 && version != 19 && version != SchemaVersion) throw new InvalidOperationException($"Catalog database schema {version} is unsupported; expected schema {SchemaVersion}.");
        if (version == 0)
        {
            command.CommandText = """
                CREATE TABLE categories(account_id TEXT NOT NULL,type TEXT NOT NULL,id TEXT NOT NULL,name TEXT NOT NULL,position INTEGER NOT NULL,PRIMARY KEY(account_id,type,id));
                CREATE TABLE items(account_id TEXT NOT NULL,type TEXT NOT NULL,id TEXT NOT NULL,category_id TEXT NOT NULL,title TEXT NOT NULL,title_sort TEXT NOT NULL,artwork TEXT,extension TEXT,rating TEXT,plot TEXT,year TEXT,genre TEXT,cast TEXT,metadata_fetched INTEGER NOT NULL DEFAULT 0,added_at INTEGER NOT NULL,favourite INTEGER NOT NULL DEFAULT 0,favourite_added_at INTEGER,resume_ms INTEGER NOT NULL DEFAULT 0,resume_updated_at INTEGER,first_indexed_at INTEGER,last_tuned_at INTEGER,visit_count INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account_id,type,id));
                CREATE INDEX items_browse ON items(account_id,type,category_id);
                CREATE INDEX items_recent_added ON items(account_id,type,added_at DESC);
                CREATE INDEX items_favourites_added ON items(account_id,type,favourite,favourite_added_at DESC);
                CREATE INDEX items_most_visited ON items(account_id,type,visit_count DESC,last_tuned_at DESC,title_sort COLLATE NOCASE,title COLLATE NOCASE,id);
                CREATE TABLE series_playback(account_id TEXT NOT NULL,series_id TEXT NOT NULL,last_episode_id TEXT NOT NULL,finished INTEGER NOT NULL DEFAULT 0,updated_at INTEGER NOT NULL,PRIMARY KEY(account_id,series_id));
                CREATE TABLE favorites(account_id TEXT NOT NULL,type TEXT NOT NULL,item_id TEXT NOT NULL,added_at INTEGER NOT NULL,PRIMARY KEY(account_id,type,item_id));
                CREATE INDEX favorites_added ON favorites(account_id,added_at DESC,type,item_id);
                PRAGMA user_version=15;
                """;
            command.ExecuteNonQuery();
        }
        else if (version == 8)
        {
            MigrateTitleCleanup(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 9)
                MigrateFavouriteAddedAt(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 10)
                MigrateVisitOrdering(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 11)
                MigrateSeriesPlayback(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 12)
                MigrateTitleOrdering(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 13)
                MigrateCatalogMetadata(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 14)
                MigrateFavorites(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 15)
                MigrateMediaProgress(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 16)
                MigrateFileSize(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 17)
                MigrateFileSizeCheckTime(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 18)
                MigrateEpisodeFileSize(connection);
        }
        using (var currentVersion = connection.CreateCommand())
        {
            currentVersion.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(currentVersion.ExecuteScalar()) == 19)
                MigrateEstimatedFileSize(connection);
        }
        using var refreshState = connection.CreateCommand();
        refreshState.CommandText = "CREATE TABLE IF NOT EXISTS catalog_refresh_state(account_id TEXT NOT NULL,type TEXT NOT NULL,last_success_utc_ms INTEGER NOT NULL,PRIMARY KEY(account_id,type))";
        refreshState.ExecuteNonQuery();
        // The provider owns the episode list, so the player records which episode ends the series;
        // "Watched Series" is true only once that episode is finished.
        using var finalEpisode = connection.CreateCommand();
        finalEpisode.CommandText = "CREATE TABLE IF NOT EXISTS series_final_episode(account_id TEXT NOT NULL,series_id TEXT NOT NULL,episode_id TEXT NOT NULL,PRIMARY KEY(account_id,series_id))";
        finalEpisode.ExecuteNonQuery();
        // Every "recently added" query asks for the account's oldest first_indexed_at (three times).
        // Without this index each of those reads every item of the account. Index only: no schema version change.
        using (var firstIndexed = connection.CreateCommand())
        {
            firstIndexed.CommandText = "SELECT COUNT(*) FROM pragma_table_info('items') WHERE name IN ('account_id','first_indexed_at')";
            if (Convert.ToInt64(firstIndexed.ExecuteScalar()) == 2)
            {
                firstIndexed.CommandText = "CREATE INDEX IF NOT EXISTS items_first_indexed ON items(account_id,first_indexed_at)";
                firstIndexed.ExecuteNonQuery();
            }
        }
        Mark("schema");
    }

    private static void MigrateMediaProgress(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "CREATE TABLE media_progress(account_id TEXT NOT NULL,kind TEXT NOT NULL,item_id TEXT NOT NULL,series_id TEXT NULL,resume_ms INTEGER NOT NULL DEFAULT 0,duration_ms INTEGER NULL,finished INTEGER NOT NULL DEFAULT 0,updated_at INTEGER NOT NULL,PRIMARY KEY(account_id,kind,item_id)); CREATE INDEX media_progress_series ON media_progress(account_id,series_id); INSERT INTO media_progress(account_id,kind,item_id,series_id,resume_ms,duration_ms,finished,updated_at) SELECT sp.account_id,'episode',sp.last_episode_id,sp.series_id,CASE WHEN sp.finished=0 THEN COALESCE(i.resume_ms,0) ELSE 0 END,NULL,sp.finished,sp.updated_at FROM series_playback sp LEFT JOIN items i ON i.account_id=sp.account_id AND i.type='Series' AND i.id=sp.series_id; PRAGMA user_version=16;");
        transaction.Commit();
    }

    private static void MigrateFileSize(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "ALTER TABLE items ADD COLUMN size_bytes INTEGER; PRAGMA user_version=17;");
        transaction.Commit();
    }

    private static void MigrateFileSizeCheckTime(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "ALTER TABLE items ADD COLUMN size_checked_at INTEGER; PRAGMA user_version=18;");
        transaction.Commit();
    }

    private static void MigrateEpisodeFileSize(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "ALTER TABLE media_progress ADD COLUMN size_bytes INTEGER; ALTER TABLE media_progress ADD COLUMN size_checked_at INTEGER; PRAGMA user_version=19;");
        transaction.Commit();
    }

    private static void MigrateEstimatedFileSize(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "ALTER TABLE items ADD COLUMN estimated_size_bytes INTEGER; ALTER TABLE media_progress ADD COLUMN estimated_size_bytes INTEGER; UPDATE items SET size_checked_at=NULL WHERE size_bytes IS NULL; UPDATE media_progress SET size_checked_at=NULL WHERE size_bytes IS NULL; PRAGMA user_version=20;");
        transaction.Commit();
    }

    public void SaveEpisodeFileSize(ProviderAccount account, string episodeId, long? sizeBytes, DateTimeOffset checkedAt)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO media_progress(account_id,kind,item_id,resume_ms,updated_at,size_bytes,size_checked_at) VALUES($account,'episode',$id,0,$checked,$size,$checked) ON CONFLICT(account_id,kind,item_id) DO UPDATE SET size_bytes=COALESCE(excluded.size_bytes,media_progress.size_bytes),size_checked_at=excluded.size_checked_at";
        command.Parameters.AddWithValue("$size", (object?)sizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$checked", checkedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$account", account.AccountId);
        command.Parameters.AddWithValue("$id", episodeId);
        command.ExecuteNonQuery();
    }

    public (long? SizeBytes, DateTimeOffset? CheckedAt) GetEpisodeFileSize(ProviderAccount account, string episodeId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT size_bytes,size_checked_at FROM media_progress WHERE account_id=$account AND kind='episode' AND item_id=$id";
        command.Parameters.AddWithValue("$account", account.AccountId);
        command.Parameters.AddWithValue("$id", episodeId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return (null, null);
        return (reader.IsDBNull(0) ? null : reader.GetInt64(0),
            reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)));
    }

    public long? GetEpisodeEstimatedFileSize(ProviderAccount account, string episodeId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT estimated_size_bytes FROM media_progress WHERE account_id=$account AND kind='episode' AND item_id=$id";
        command.Parameters.AddWithValue("$account", account.AccountId);
        command.Parameters.AddWithValue("$id", episodeId);
        var value = command.ExecuteScalar();
        return value is long bytes ? bytes : null;
    }

    public void SaveEpisodeEstimatedFileSize(ProviderAccount account, string episodeId, long? bytes)
    {
        if (bytes is not > 0) return;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO media_progress(account_id,kind,item_id,resume_ms,updated_at,estimated_size_bytes) VALUES($account,'episode',$id,0,$now,$size) ON CONFLICT(account_id,kind,item_id) DO UPDATE SET estimated_size_bytes=excluded.estimated_size_bytes";
        command.Parameters.AddWithValue("$account", account.AccountId);
        command.Parameters.AddWithValue("$id", episodeId);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$size", bytes.Value);
        command.ExecuteNonQuery();
    }

    private static void MigrateFavorites(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE favorites(account_id TEXT NOT NULL,type TEXT NOT NULL,item_id TEXT NOT NULL,added_at INTEGER NOT NULL,PRIMARY KEY(account_id,type,item_id)); CREATE INDEX favorites_added ON favorites(account_id,added_at DESC,type,item_id); INSERT INTO favorites(account_id,type,item_id,added_at) SELECT account_id,type,id,COALESCE(favourite_added_at,0) FROM items WHERE favourite=1; PRAGMA user_version=15;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateCatalogMetadata(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "ALTER TABLE items ADD COLUMN year TEXT; ALTER TABLE items ADD COLUMN genre TEXT; ALTER TABLE items ADD COLUMN cast TEXT; ALTER TABLE items ADD COLUMN metadata_fetched INTEGER NOT NULL DEFAULT 0; PRAGMA user_version=14;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void SaveMetadata(ProviderAccount account, CatalogItemType type, string itemId, CatalogMetadata metadata)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE items SET year=$year,rating=$rating,genre=$genre,plot=$plot,[cast]=$cast,size_bytes=COALESCE($size,size_bytes),estimated_size_bytes=COALESCE($estimate,estimated_size_bytes),size_checked_at=CASE WHEN $size IS NOT NULL THEN $checkedAt ELSE size_checked_at END,metadata_fetched=1 WHERE account_id=$a AND type=$type AND id=$id";
        command.Parameters.AddWithValue("$year", (object?)metadata.Year ?? DBNull.Value);
        command.Parameters.AddWithValue("$rating", (object?)metadata.Rating ?? DBNull.Value);
        command.Parameters.AddWithValue("$genre", (object?)metadata.Genre ?? DBNull.Value);
        command.Parameters.AddWithValue("$plot", (object?)metadata.Plot ?? DBNull.Value);
        command.Parameters.AddWithValue("$cast", (object?)metadata.Cast ?? DBNull.Value);
        command.Parameters.AddWithValue("$size", (object?)metadata.SizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$estimate", (object?)metadata.EstimatedSizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$checkedAt", (metadata.SizeCheckedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$id", itemId);
        command.ExecuteNonQuery();
    }

    public void SaveMovieFileSize(ProviderAccount account, string itemId, long? sizeBytes, DateTimeOffset checkedAt)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE items SET size_bytes=COALESCE($size,size_bytes),size_checked_at=$checked WHERE account_id=$account AND type='Movie' AND id=$id";
        command.Parameters.AddWithValue("$size", (object?)sizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$checked", checkedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$account", account.AccountId);
        command.Parameters.AddWithValue("$id", itemId);
        command.ExecuteNonQuery();
    }

    public long? GetMovieFileSize(ProviderAccount account, string itemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT size_bytes FROM items WHERE account_id=$account AND type='Movie' AND id=$id";
        command.Parameters.AddWithValue("$account", account.AccountId);
        command.Parameters.AddWithValue("$id", itemId);
        return command.ExecuteScalar() is long bytes ? bytes : null;
    }

    public CatalogMetadata? GetMetadata(ProviderAccount account, CatalogItemType type, string itemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT year,rating,genre,plot,[cast],metadata_fetched,size_bytes,size_checked_at,estimated_size_bytes FROM items WHERE account_id=$a AND type=$type AND id=$id";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$id", itemId);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetInt32(5) == 0) return null;
        return new CatalogMetadata(ReadNullable(reader, 0), ReadNullable(reader, 1), ReadNullable(reader, 2),
            ReadNullable(reader, 3), ReadNullable(reader, 4), reader.IsDBNull(6) ? null : reader.GetInt64(6),
            reader.IsDBNull(7) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
            reader.IsDBNull(8) ? null : reader.GetInt64(8));
    }

    private static string? ReadNullable(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static void MigrateSeriesPlayback(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE series_playback(account_id TEXT NOT NULL,series_id TEXT NOT NULL,last_episode_id TEXT NOT NULL,finished INTEGER NOT NULL DEFAULT 0,updated_at INTEGER NOT NULL,PRIMARY KEY(account_id,series_id)); PRAGMA user_version=12;";
        command.ExecuteNonQuery();
    }

    private static void MigrateTitleOrdering(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        var rows = new List<(string Account, string Type, string Id, string Title)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT account_id,type,id,title FROM items";
            using var reader = select.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }
        foreach (var row in rows)
            Execute(connection, transaction, "UPDATE items SET title_sort=$sort WHERE account_id=$a AND type=$type AND id=$id",
                ("$sort", SortTitle(row.Title)), ("$a", row.Account), ("$type", row.Type), ("$id", row.Id));
        Execute(connection, transaction, "DROP INDEX IF EXISTS items_most_visited; CREATE INDEX items_most_visited ON items(account_id,type,visit_count DESC,last_tuned_at DESC,title_sort COLLATE NOCASE,title COLLATE NOCASE,id); PRAGMA user_version=13;");
        transaction.Commit();
    }

    private static void MigrateVisitOrdering(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var columns = connection.CreateCommand())
        {
            columns.Transaction = transaction;
            columns.CommandText = "PRAGMA table_info(items)";
            using var reader = columns.ExecuteReader();
            while (reader.Read()) existingColumns.Add(reader.GetString(1));
        }
        command.CommandText = "ALTER TABLE items ADD COLUMN title_sort TEXT NOT NULL DEFAULT ''; ALTER TABLE items ADD COLUMN visit_count INTEGER NOT NULL DEFAULT 0;" +
            (existingColumns.Contains("last_tuned_at") ? string.Empty : " ALTER TABLE items ADD COLUMN last_tuned_at INTEGER;");
        command.ExecuteNonQuery();
        var rows = new List<(string Account, string Type, string Id, string SortTitle)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT account_id,type,id,title FROM items";
            using var reader = select.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), SortTitle(reader.GetString(3))));
        }
        foreach (var row in rows)
            Execute(connection, transaction, "UPDATE items SET title_sort=$sort WHERE account_id=$a AND type=$type AND id=$id",
                ("$sort", row.SortTitle), ("$a", row.Account), ("$type", row.Type), ("$id", row.Id));
        command.CommandText = "CREATE INDEX items_most_visited ON items(account_id,type,visit_count DESC,last_tuned_at DESC,title_sort,id); PRAGMA user_version=11;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void MigrateTitleCleanup(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT account_id,type,id,title FROM items WHERE title LIKE '%(%' OR title LIKE '%[%';";
        var titles = new List<(string AccountId, string Type, string Id, string Title)>();
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read()) titles.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), CleanTitle(reader.GetString(3))));
        }
        foreach (var row in titles)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE items SET title=$title WHERE account_id=$account AND type=$type AND id=$id";
            update.Parameters.AddWithValue("$title", row.Title);
            update.Parameters.AddWithValue("$account", row.AccountId);
            update.Parameters.AddWithValue("$type", row.Type);
            update.Parameters.AddWithValue("$id", row.Id);
            update.ExecuteNonQuery();
        }
        using (var version = connection.CreateCommand())
        {
            version.Transaction = transaction;
            version.CommandText = "PRAGMA user_version=9";
            version.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void MigrateFavouriteAddedAt(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var columnList = connection.CreateCommand())
        {
            columnList.Transaction = transaction;
            columnList.CommandText = "PRAGMA table_info(items)";
            using var reader = columnList.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "ALTER TABLE items ADD COLUMN favourite_added_at INTEGER;";
        command.ExecuteNonQuery();
        if (columns.Contains("account_id") && columns.Contains("type") && columns.Contains("favourite"))
        {
            command.CommandText = "CREATE INDEX items_favourites_added ON items(account_id,type,favourite,favourite_added_at DESC);";
            command.ExecuteNonQuery();
        }
        command.CommandText = "PRAGMA user_version=10;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static string CleanTitle(string? title)
    {
        var cleaned = Whitespace.Replace(EmptyBrackets.Replace(CatalogTitleFormatter.Clean(title), " "), " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) || !cleaned.Any(char.IsLetterOrDigit) ? "Untitled" : cleaned;
    }

    // Tie-break keys group Unicode letters first, digits second, and punctuation/symbols last.
    // Preserve the whole title so punctuation does not turn a leading number into a letter.
    private static string SortTitle(string? title)
    {
        var cleaned = CleanTitle(title);
        var first = cleaned[0];
        var bucket = char.IsLetter(first) ? '0' : char.IsDigit(first) ? '1' : '2';
        return $"{bucket}{cleaned}";
    }

    public bool ReplaceSnapshot(ProviderAccount account, CatalogItemType type, IReadOnlyList<ChannelGroup> groups, IReadOnlyList<Channel> channels, DateTimeOffset? successAt = null)
    {
        using var phase = PerfScope.BeginPhase("sqliteUpsertTransaction");
        var started = Stopwatch.GetTimestamp();
        var step = started;
        var typeName = TypeName(type);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (channels.Count == 0)
        {
            using var existing = connection.CreateCommand();
            existing.Transaction = transaction;
            existing.CommandText = "SELECT (SELECT COUNT(*) FROM categories WHERE account_id=$a AND type=$type) + (SELECT COUNT(*) FROM items WHERE account_id=$a AND type=$type)";
            existing.Parameters.AddWithValue("$a", account.AccountId);
            existing.Parameters.AddWithValue("$type", typeName);
            if (Convert.ToInt64(existing.ExecuteScalar()) > 0) return false;
        }
        Execute(connection, transaction, "DELETE FROM categories WHERE account_id=$account AND type=$type; DROP TABLE IF EXISTS temp.incoming_item_ids; CREATE TEMP TABLE incoming_item_ids(id TEXT PRIMARY KEY);", ("$account", account.AccountId), ("$type", typeName));
        for (var i = 0; i < groups.Count; i++)
            Execute(connection, transaction, "INSERT INTO categories(account_id,type,id,name,position) VALUES($a,$type,$id,$name,$pos)", ("$a", account.AccountId), ("$type", typeName), ("$id", groups[i].Id), ("$name", groups[i].Name), ("$pos", groups[i].SortOrder ?? i));
        foreach (var channel in channels)
        {
            Execute(connection, transaction, "INSERT INTO items(account_id,type,id,category_id,title,title_sort,artwork,extension,added_at,first_indexed_at,size_bytes,estimated_size_bytes) VALUES($a,$type,$id,$cat,$title,$sort,$art,$ext,$added,$now,$size,$estimate) ON CONFLICT(account_id,type,id) DO UPDATE SET category_id=excluded.category_id,title=excluded.title,title_sort=excluded.title_sort,artwork=excluded.artwork,extension=excluded.extension,added_at=excluded.added_at,size_bytes=COALESCE(excluded.size_bytes,items.size_bytes),estimated_size_bytes=COALESCE(excluded.estimated_size_bytes,items.estimated_size_bytes)",
                ("$a", account.AccountId), ("$type", typeName), ("$id", channel.Id), ("$cat", channel.GroupId ?? string.Empty), ("$title", CleanTitle(channel.Name)), ("$sort", SortTitle(channel.Name)), ("$art", channel.LogoUri?.ToString()), ("$ext", channel.Source.ContainerExtension ?? DefaultExtension(type)), ("$added", channel.AddedAt?.ToUnixTimeMilliseconds() ?? 0), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$size", (object?)FileSizeFormatter.ParseBytes(channel.Metadata.GetValueOrDefault("size_bytes")) ?? DBNull.Value),
                ("$estimate", (object?)FileSizeFormatter.ParseBytes(channel.Metadata.GetValueOrDefault("estimated_size_bytes")) ?? DBNull.Value));
            Execute(connection, transaction, "INSERT INTO incoming_item_ids(id) VALUES($id)", ("$id", channel.Id));
        }
        Execute(connection, transaction, "DELETE FROM items WHERE account_id=$a AND type=$type AND id NOT IN (SELECT id FROM incoming_item_ids)",
            ("$a", account.AccountId), ("$type", typeName));
        Execute(connection, transaction, "INSERT INTO catalog_refresh_state(account_id,type,last_success_utc_ms) VALUES($a,$type,$at) ON CONFLICT(account_id,type) DO UPDATE SET last_success_utc_ms=excluded.last_success_utc_ms",
            ("$a", account.AccountId), ("$type", typeName), ("$at", (successAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds()));
        transaction.Commit();
        var committed = Stopwatch.GetTimestamp();
        _timing?.Invoke($"catalog.refresh.{typeName}", "commit",
            (long)Stopwatch.GetElapsedTime(started, committed).TotalMilliseconds,
            (long)Stopwatch.GetElapsedTime(step, committed).TotalMilliseconds);
        return true;
    }

    public DateTimeOffset? GetLastRefreshSuccess(ProviderAccount account, CatalogItemType type)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT last_success_utc_ms FROM catalog_refresh_state WHERE account_id=$a AND type=$type";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        var value = command.ExecuteScalar();
        return value is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(value));
    }

    public int GetParserVersion(ProviderAccount account, CatalogItemType type)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM catalog_parser_versions WHERE account_id=$a AND type=$type";
        command.Parameters.AddWithValue("$a", account.AccountId); command.Parameters.AddWithValue("$type", TypeName(type));
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    public bool HasItems(ProviderAccount account, CatalogItemType type)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM items WHERE account_id=$a AND type=$type)";
        command.Parameters.AddWithValue("$a", account.AccountId); command.Parameters.AddWithValue("$type", TypeName(type));
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    public void SetParserVersion(ProviderAccount account, CatalogItemType type, int version)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO catalog_parser_versions(account_id,type,version) VALUES($a,$type,$v) ON CONFLICT(account_id,type) DO UPDATE SET version=excluded.version";
        command.Parameters.AddWithValue("$a", account.AccountId); command.Parameters.AddWithValue("$type", TypeName(type)); command.Parameters.AddWithValue("$v", version);
        command.ExecuteNonQuery();
    }

    public int RefreshSeriesArtwork(ProviderAccount account, IReadOnlyList<Channel> channels, int parserVersion)
    {
        using var connection = Open(); using var transaction = connection.BeginTransaction();
        var updated = 0;
        foreach (var channel in channels)
        {
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE items SET artwork=COALESCE($art,artwork) WHERE account_id=$a AND type='Series' AND id=$id";
            command.Parameters.AddWithValue("$art", (object?)channel.LogoUri?.ToString() ?? DBNull.Value);
            command.Parameters.AddWithValue("$a", account.AccountId); command.Parameters.AddWithValue("$id", channel.Id);
            updated += command.ExecuteNonQuery();
        }
        using (var version = connection.CreateCommand())
        {
            version.Transaction = transaction;
            version.CommandText = "INSERT INTO catalog_parser_versions(account_id,type,version) VALUES($a,'Series',$v) ON CONFLICT(account_id,type) DO UPDATE SET version=excluded.version";
            version.Parameters.AddWithValue("$a", account.AccountId); version.Parameters.AddWithValue("$v", parserVersion);
            version.ExecuteNonQuery();
        }
        transaction.Commit();
        return updated;
    }

    public IReadOnlyList<ChannelGroup> GetGroups(ProviderAccount account, CatalogItemType type)
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,name,position FROM categories WHERE account_id=$a AND type=$type ORDER BY position,id"; command.Parameters.AddWithValue("$a", account.AccountId); command.Parameters.AddWithValue("$type", TypeName(type));
        using var reader = command.ExecuteReader(); var rows = new List<ChannelGroup>();
        while (reader.Read()) rows.Add(new(account.AccountId, reader.GetString(0), reader.GetString(1), reader.GetString(1), reader.GetInt32(2)));
        return rows;
    }

    public bool HasAnyCatalogRows(ProviderAccount account)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM categories WHERE account_id=$a) OR EXISTS(SELECT 1 FROM items WHERE account_id=$a)";
        command.Parameters.AddWithValue("$a", account.AccountId);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    public IReadOnlyList<CatalogCategoryShelfDescriptor> GetCategoryShelfDescriptors(
        ProviderAccount account, CatalogItemType type, string? filter = null, bool includeEmptyCategories = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id,c.name,c.position,COUNT(i.id),MAX(i.added_at)
            FROM categories c
            LEFT JOIN items i ON i.account_id=c.account_id AND i.type=c.type AND i.category_id=c.id
              AND ($filter IS NULL OR c.name LIKE $pattern ESCAPE '\' OR i.title LIKE $pattern ESCAPE '\')
            WHERE c.account_id=$a AND c.type=$type
            GROUP BY c.id,c.name,c.position
            HAVING $includeEmpty=1 OR COUNT(i.id)>0
            ORDER BY c.position,c.id;
            """;
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$filter", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : filter);
        command.Parameters.AddWithValue("$pattern", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : "%" + filter.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        command.Parameters.AddWithValue("$includeEmpty", includeEmptyCategories ? 1 : 0);
        using var reader = command.ExecuteReader();
        var rows = new List<CatalogCategoryShelfDescriptor>();
        while (reader.Read())
        {
            var group = new ChannelGroup(account.AccountId, reader.GetString(0), reader.GetString(1), reader.GetString(1), reader.GetInt32(2));
            DateTimeOffset? added = reader.IsDBNull(4) || reader.GetInt64(4) <= 0
                ? null
                : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4));
            rows.Add(new(group, reader.GetInt32(3), added));
        }
        return rows;
    }

    public CatalogPage GetChannels(ProviderAccount account, CatalogItemType type, string? groupId = null, string? filter = null, int offset = 0, int limit = 100, bool mostVisited = false,
        CatalogItemSortOrder? sortOrder = null)
        => GetChannels(account, null, type, groupId, filter, offset, limit, mostVisited, sortOrder);

    public IReadOnlyList<string> GetCategoryChannelIds(ProviderAccount account, CatalogItemType type, string categoryId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM items WHERE account_id=$a AND type=$type AND category_id=$cat ORDER BY title COLLATE NOCASE,id";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$cat", categoryId);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>Returns a title-ordered shelf preview with usable artwork stably preferred.</summary>
    public IReadOnlyList<Channel> GetArtworkFirstPreview(ProviderAccount account, ProviderConnection? connection,
        CatalogItemType type, int limit = 12, string? filter = null) =>
        GetOrderedItems(account, type, connection, "1=1", "title COLLATE NOCASE,id", limit, filter, artworkFirst: true);

    public IReadOnlySet<string> GetFinishedMovieIds(ProviderAccount account, string categoryId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT i.id FROM items i JOIN media_progress p ON p.account_id=i.account_id AND p.kind='movie' AND p.item_id=i.id WHERE i.account_id=$a AND i.type='Movie' AND i.category_id=$cat AND p.finished=1";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$cat", categoryId);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public Channel? GetChannel(ProviderAccount account, ProviderConnection? providerConnection, CatalogItemType type, string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,category_id,title,artwork,extension,added_at,year,rating,genre,plot,[cast],size_bytes,estimated_size_bytes FROM items WHERE account_id=$a AND type=$type AND id=$id LIMIT 1";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var resolvedId = reader.GetString(0);
        Uri? artwork = Uri.TryCreate(reader.IsDBNull(3) ? null : reader.GetString(3), UriKind.Absolute, out var uri) ? uri : null;
        DateTimeOffset? added = reader.IsDBNull(5) || reader.GetInt64(5) == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));
        var title = CleanTitle(reader.GetString(2));
        var extension = reader.IsDBNull(4) ? null : reader.GetString(4);
        return new Channel(account.AccountId, resolvedId, reader.IsDBNull(1) ? null : reader.GetString(1), title, title,
            artwork, added, null, StreamSourceFor(providerConnection, type, resolvedId, extension), ReadChannelMetadata(reader, 6));
    }

    public CatalogPage GetChannels(ProviderAccount account, ProviderConnection? providerConnection, CatalogItemType type, string? groupId = null, string? filter = null, int offset = 0, int limit = 100, bool mostVisited = false,
        CatalogItemSortOrder? sortOrder = null)
    {
        using var sqliteConnection = Open();
        var where = "account_id=$a AND type=$type AND ($cat IS NULL OR category_id=$cat) AND ($filter IS NULL OR title LIKE $pattern ESCAPE '\\')";
        using var count = sqliteConnection.CreateCommand(); count.CommandText = $"SELECT COUNT(*) FROM items WHERE {where}";
        AddBrowseParameters(count, account, type, groupId, filter);
        var total = Convert.ToInt32(count.ExecuteScalar());
        var ordering = sortOrder switch
        {
            CatalogItemSortOrder.MostVisited => "visit_count DESC,last_tuned_at DESC,title_sort COLLATE NOCASE,title COLLATE NOCASE,id",
            CatalogItemSortOrder.AlphabeticalAsc => "title COLLATE NOCASE,id",
            CatalogItemSortOrder.AlphabeticalDesc => "title COLLATE NOCASE DESC,id DESC",
            CatalogItemSortOrder.RecentlyAdded => "added_at DESC,title COLLATE NOCASE,id",
            CatalogItemSortOrder.RecentlyUpdated => "first_indexed_at DESC,title COLLATE NOCASE,id",
            _ when mostVisited => "visit_count DESC,last_tuned_at DESC,title_sort COLLATE NOCASE,title COLLATE NOCASE,id",
            _ => "title COLLATE NOCASE,id",
        };
        using var command = sqliteConnection.CreateCommand(); command.CommandText = $"SELECT id,category_id,title,artwork,extension,added_at,year,rating,genre,plot,[cast],size_bytes,estimated_size_bytes FROM items WHERE {where} ORDER BY {ordering} LIMIT $limit OFFSET $offset";
        AddBrowseParameters(command, account, type, groupId, filter); command.Parameters.AddWithValue("$limit", Math.Max(1, limit)); command.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        using var reader = command.ExecuteReader(); var rows = new List<Channel>();
        while (reader.Read())
        {
            var id = reader.GetString(0); Uri? artwork = Uri.TryCreate(reader.IsDBNull(3) ? null : reader.GetString(3), UriKind.Absolute, out var uri) ? uri : null;
            DateTimeOffset? added = reader.IsDBNull(5) || reader.GetInt64(5) == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));
            var title = CleanTitle(reader.GetString(2));
            var extension = reader.IsDBNull(4) ? null : reader.GetString(4);
            rows.Add(new(account.AccountId, id, reader.IsDBNull(1) ? null : reader.GetString(1), title, title, artwork, added, null, StreamSourceFor(providerConnection, type, id, extension), ReadChannelMetadata(reader, 6)));
        }
        return new(rows, total);
    }

    public IReadOnlyList<CatalogCategoryMatchCount> GetCategoryMatchCounts(ProviderAccount account, CatalogItemType type, string filter)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT category_id,COUNT(*) FROM items WHERE account_id=$a AND type=$type AND ($filter IS NULL OR title LIKE $pattern ESCAPE '\\') GROUP BY category_id";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$filter", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : filter);
        command.Parameters.AddWithValue("$pattern", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : "%" + filter.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        using var reader = command.ExecuteReader();
        var counts = new List<CatalogCategoryMatchCount>();
        while (reader.Read())
            counts.Add(new(reader.GetString(0), reader.GetInt32(1)));
        return counts;
    }

    public IReadOnlyList<Channel> GetAllChannels(
        ProviderAccount account,
        ProviderConnection? providerConnection,
        CatalogItemType type,
        string groupId,
        int pageSize = 100)
    {
        var batchSize = Math.Max(1, pageSize);
        var firstPage = GetChannels(account, providerConnection, type, groupId, offset: 0, limit: batchSize);
        if (firstPage.TotalCount <= firstPage.Items.Count)
            return firstPage.Items;

        var channels = new List<Channel>(firstPage.TotalCount);
        channels.AddRange(firstPage.Items);
        for (var offset = firstPage.Items.Count; offset < firstPage.TotalCount; offset += batchSize)
            channels.AddRange(GetChannels(account, providerConnection, type, groupId, offset: offset, limit: batchSize).Items);
        return channels;
    }

    public IReadOnlyDictionary<string, CatalogPage> GetChannelsGroupedByCategory(
        ProviderAccount account,
        ProviderConnection? connection,
        CatalogItemType type,
        string? filter = null,
        int limit = 100,
        IReadOnlyCollection<string>? categoryIds = null,
        IReadOnlySet<string>? unfilteredCategoryIds = null,
        CatalogItemSortOrder? sortOrder = null)
    {
        using var sqliteConnection = Open();
        using var command = sqliteConnection.CreateCommand();
        var categoryParameters = categoryIds?.Distinct(StringComparer.Ordinal).ToArray();
        var categoryClause = categoryParameters is null ? string.Empty :
            " AND category_id IN (" + string.Join(",", categoryParameters.Select((_, index) => "$category" + index)) + ")";
        var allCategoryParameters = unfilteredCategoryIds?.Intersect(categoryParameters ?? Array.Empty<string>(), StringComparer.Ordinal).ToArray()
            ?? Array.Empty<string>();
        var titleFilterClause = allCategoryParameters.Length == 0
            ? "($filter IS NULL OR title LIKE $pattern ESCAPE '\\')"
            : "(category_id IN (" + string.Join(",", allCategoryParameters.Select((_, index) => "$allCategory" + index)) + ") OR $filter IS NULL OR title LIKE $pattern ESCAPE '\\')";
        var ordering = sortOrder switch
        {
            CatalogItemSortOrder.MostVisited => "visit_count DESC,last_tuned_at DESC,title_sort COLLATE NOCASE,title COLLATE NOCASE,id",
            CatalogItemSortOrder.AlphabeticalAsc => "title COLLATE NOCASE,id",
            CatalogItemSortOrder.AlphabeticalDesc => "title COLLATE NOCASE DESC,id DESC",
            CatalogItemSortOrder.RecentlyAdded => "added_at DESC,title COLLATE NOCASE,id",
            CatalogItemSortOrder.RecentlyUpdated => "first_indexed_at DESC,title COLLATE NOCASE,id",
            _ => "title,id",
        };
        command.CommandText = $"""
            WITH ranked AS (
                SELECT id, category_id, title, artwork, extension, added_at, year, rating, genre, plot, [cast], size_bytes, estimated_size_bytes,
                       COUNT(*) OVER (PARTITION BY category_id) AS total_count,
                       MAX(added_at) OVER (PARTITION BY category_id) AS latest_added_at,
                       ROW_NUMBER() OVER (PARTITION BY category_id ORDER BY
                           CASE WHEN lower(artwork) LIKE 'http://%' OR lower(artwork) LIKE 'https://%' THEN 0 ELSE 1 END,
                           {ordering}) AS row_number
                FROM items
                WHERE account_id=$a AND type=$type{categoryClause} AND {titleFilterClause}
            )
            SELECT id, category_id, title, artwork, extension, added_at, total_count, latest_added_at, year, rating, genre, plot, [cast], size_bytes, estimated_size_bytes, row_number
            FROM ranked
            WHERE row_number <= $limit
            ORDER BY category_id, row_number;
            """;
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$filter", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : filter);
        command.Parameters.AddWithValue("$pattern", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : "%" + filter.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        if (categoryParameters is not null)
            for (var index = 0; index < categoryParameters.Length; index++)
                command.Parameters.AddWithValue("$category" + index, categoryParameters[index]);
        for (var index = 0; index < allCategoryParameters.Length; index++)
            command.Parameters.AddWithValue("$allCategory" + index, allCategoryParameters[index]);

        var pages = new Dictionary<string, List<Channel>>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var latestAddedAt = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var categoryId = reader.GetString(1);
            var id = reader.GetString(0);
            Uri? artwork = Uri.TryCreate(reader.IsDBNull(3) ? null : reader.GetString(3), UriKind.Absolute, out var uri) ? uri : null;
            DateTimeOffset? added = reader.IsDBNull(5) || reader.GetInt64(5) == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));
            var extension = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (!pages.TryGetValue(categoryId, out var rows))
            {
                rows = new List<Channel>();
                pages[categoryId] = rows;
                counts[categoryId] = reader.GetInt32(6);
                var latestAddedMilliseconds = reader.IsDBNull(7) ? 0 : reader.GetInt64(7);
                latestAddedAt[categoryId] = latestAddedMilliseconds > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(latestAddedMilliseconds)
                    : null;
            }
            var title = CleanTitle(reader.GetString(2));
            rows.Add(new(account.AccountId, id, categoryId, title, title, artwork, added, null, StreamSourceFor(connection, type, id, extension), ReadChannelMetadata(reader, 8)));
        }

        return pages.ToDictionary(pair => pair.Key,
            pair => new CatalogPage(pair.Value, counts[pair.Key], latestAddedAt[pair.Key]), StringComparer.Ordinal);
    }

    public IReadOnlyList<Channel> GetRecentlyAdded(ProviderAccount account, CatalogItemType type, ProviderConnection? connection = null, int limit = 200, string? filter = null)
    {
        var capped = Math.Clamp(limit, 0, 200);
        if (capped == 0) return Array.Empty<Channel>();
        // Providers often list one title under several categories with different ids. A "recently
        // added shelf should show it once (the newest entry wins). Expand the candidate window
        // until deduplication fills the shelf or the query has reached the end of the results.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var distinct = new List<Channel>(capped);
        var fetchLimit = capped * 4;
        while (true)
        {
            var candidates = GetOrderedItems(account, type, connection,
                "(added_at > 0 OR first_indexed_at > (SELECT MIN(first_indexed_at) + 300000 FROM items WHERE account_id=$a))",
                "MAX(added_at,CASE WHEN first_indexed_at > (SELECT MIN(first_indexed_at) + 300000 FROM items WHERE account_id=$a) THEN first_indexed_at ELSE 0 END) DESC, id ASC",
                fetchLimit, filter, useRecentlyAddedSortKey: true, artworkFirst: true);
            foreach (var item in candidates)
            {
                if (!seen.Add(DuplicateTitleKey(item))) continue;
                distinct.Add(item);
                if (distinct.Count == capped) return distinct;
            }
            if (candidates.Count < fetchLimit || fetchLimit > int.MaxValue / 2) return distinct;
            fetchLimit *= 2;
        }
    }

    /// <summary>Returns a bounded Spotlight pool ordered by effective add time. Only movie and series pools are supported.</summary>
    public IReadOnlyList<Channel> GetSpotlightRecentlyAddedCandidates(ProviderAccount account, CatalogItemType type,
        ProviderConnection? connection = null, int limit = SpotlightSelector.CandidatePoolLimit)
    {
        ValidateSpotlightType(type);
        var capped = Math.Clamp(limit, 0, SpotlightSelector.CandidatePoolLimit);
        if (capped == 0) return Array.Empty<Channel>();
        var pool = GetOrderedItems(account, type, connection,
            "(added_at > 0 OR first_indexed_at > (SELECT MIN(first_indexed_at) + 300000 FROM items WHERE account_id=$a))",
            "MAX(added_at,CASE WHEN first_indexed_at > (SELECT MIN(first_indexed_at) + 300000 FROM items WHERE account_id=$a) THEN first_indexed_at ELSE 0 END) DESC,id ASC",
            Math.Min(1600, capped * 4), useRecentlyAddedSortKey: true, artworkFirst: true);
        return pool.GroupBy(DuplicateTitleKey, StringComparer.Ordinal).Select(group => group.First()).Take(capped).ToArray();
    }

    /// <summary>Returns a bounded Spotlight pool from one selected category; a missing category yields no rows.</summary>
    public IReadOnlyList<Channel> GetSpotlightCategoryCandidates(ProviderAccount account, CatalogItemType type,
        string categoryId, ProviderConnection? connection = null, int limit = SpotlightSelector.CandidatePoolLimit)
    {
        ValidateSpotlightType(type);
        if (string.IsNullOrWhiteSpace(categoryId)) return Array.Empty<Channel>();
        var capped = Math.Clamp(limit, 0, SpotlightSelector.CandidatePoolLimit);
        if (capped == 0) return Array.Empty<Channel>();
        using var database = Open();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT id,category_id,title,artwork,extension,added_at,year,rating,genre,plot,[cast],size_bytes,estimated_size_bytes FROM items WHERE account_id=$a AND type=$type AND category_id=$category ORDER BY CASE WHEN lower(artwork) LIKE 'http://%' OR lower(artwork) LIKE 'https://%' THEN 0 ELSE 1 END,MAX(added_at,COALESCE(first_indexed_at,0)) DESC,id ASC LIMIT $limit";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$category", categoryId);
        command.Parameters.AddWithValue("$limit", Math.Min(1600, capped * 4));
        var rows = new List<Channel>(capped);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var title = CleanTitle(reader.GetString(2));
            DateTimeOffset? added = reader.IsDBNull(5) || reader.GetInt64(5) == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));
            rows.Add(new Channel(account.AccountId, id, reader.IsDBNull(1) ? null : reader.GetString(1), title, title,
                Uri.TryCreate(reader.IsDBNull(3) ? null : reader.GetString(3), UriKind.Absolute, out var artwork) ? artwork : null,
                added, null, StreamSourceFor(connection, type, id, reader.IsDBNull(4) ? null : reader.GetString(4)), ReadChannelMetadata(reader, 6)));
        }
        return rows.GroupBy(DuplicateTitleKey, StringComparer.Ordinal).Select(group => group.First()).Take(capped).ToArray();
    }

    /// <summary>Applies the existing unexplored-folder eligibility rule without adding a Live TV path.</summary>
    public IReadOnlyList<Channel> GetSpotlightUnexploredCandidates(ProviderAccount account, CatalogItemType type,
        ProviderConnection? connection, IReadOnlyCollection<string>? recentlyOpenedCategoryIds = null,
        int categoryLimit = 6, int itemsPerCategory = 3)
    {
        ValidateSpotlightType(type);
        return GetSpotlightCandidates(account, type, connection,
            recentlyOpenedCategoryIds ?? Array.Empty<string>(), categoryLimit, itemsPerCategory);
    }

    private static void ValidateSpotlightType(CatalogItemType type)
    {
        if (type is not (CatalogItemType.Movie or CatalogItemType.Series))
            throw new ArgumentOutOfRangeException(nameof(type), "Spotlight supports movies and series only.");
    }

    public IReadOnlyList<Channel> GetSpotlightCandidates(
        ProviderAccount account,
        CatalogItemType type,
        ProviderConnection? connection,
        IReadOnlyCollection<string> recentlyOpenedCategoryIds,
        int categoryLimit = 6,
        int itemsPerCategory = 3)
    {
        var categories = Math.Clamp(categoryLimit, 1, 12);
        var perCategory = Math.Clamp(itemsPerCategory, 1, 6);
        using var sqliteConnection = Open();
        using var command = sqliteConnection.CreateCommand();
        var excluded = recentlyOpenedCategoryIds.Distinct(StringComparer.Ordinal).ToArray();
        var excludedClause = excluded.Length == 0 ? string.Empty :
            " AND i.category_id NOT IN (" + string.Join(",", excluded.Select((_, index) => "$visited" + index)) + ")";
        command.CommandText = $"""
            WITH most_visited_categories AS (
                SELECT category_id FROM items WHERE account_id=$a AND type=$type
                GROUP BY category_id HAVING SUM(visit_count) > 0
                ORDER BY SUM(visit_count) DESC, category_id LIMIT 2
            ), eligible AS (
                SELECT i.id, i.category_id, i.title, i.artwork, i.extension, i.added_at, i.year,
                       i.rating, i.genre, i.plot, i.[cast], i.size_bytes, i.estimated_size_bytes,
                       CASE WHEN i.added_at > 0 THEN i.added_at ELSE COALESCE(i.first_indexed_at, 0) END AS effective_added,
                       ROW_NUMBER() OVER (PARTITION BY i.category_id ORDER BY
                           CASE WHEN lower(i.artwork) LIKE 'http://%' OR lower(i.artwork) LIKE 'https://%' THEN 0 ELSE 1 END,
                           CASE WHEN i.added_at > 0 THEN i.added_at ELSE COALESCE(i.first_indexed_at, 0) END DESC, i.id) AS item_rank
                FROM items i
                WHERE i.account_id=$a AND i.type=$type AND i.visit_count=0 AND i.favourite=0 AND i.resume_ms=0
                  AND NOT EXISTS (SELECT 1 FROM favorites f WHERE f.account_id=i.account_id AND f.type=i.type AND f.item_id=i.id)
                  AND NOT EXISTS (SELECT 1 FROM media_progress mp WHERE mp.account_id=i.account_id
                      AND mp.kind=CASE i.type WHEN 'Movie' THEN 'movie' WHEN 'Series' THEN 'series' ELSE 'live' END
                      AND mp.item_id=i.id AND mp.finished=1)
                  AND NOT EXISTS (SELECT 1 FROM series_playback sp WHERE sp.account_id=i.account_id
                      AND sp.series_id=i.id AND sp.finished=1)
                  AND NOT EXISTS (SELECT 1 FROM most_visited_categories mvc WHERE mvc.category_id=i.category_id){excludedClause}
            ), selected_categories AS (
                SELECT category_id, MAX(effective_added) AS newest
                FROM eligible GROUP BY category_id ORDER BY newest DESC, category_id LIMIT $categoryLimit
            )
            SELECT e.id,e.category_id,e.title,e.artwork,e.extension,e.added_at,
                   e.year,e.rating,e.genre,e.plot,e.[cast],e.effective_added,e.item_rank,e.size_bytes,e.estimated_size_bytes
            FROM eligible e JOIN selected_categories c ON c.category_id=e.category_id
            WHERE e.item_rank <= $itemsPerCategory
            ORDER BY e.effective_added DESC,e.category_id,e.id;
            """;
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$categoryLimit", categories);
        command.Parameters.AddWithValue("$itemsPerCategory", perCategory);
        for (var index = 0; index < excluded.Length; index++)
            command.Parameters.AddWithValue("$visited" + index, excluded[index]);

        var rows = new List<Channel>(categories * perCategory);
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var categoryId = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var title = CleanTitle(reader.GetString(2));
            var effectiveAddedMilliseconds = reader.IsDBNull(11) ? 0 : reader.GetInt64(11);
            var channel = new Channel(account.AccountId, id, categoryId, title, title,
                Uri.TryCreate(reader.IsDBNull(3) ? null : reader.GetString(3), UriKind.Absolute, out var artwork) ? artwork : null,
                effectiveAddedMilliseconds == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(effectiveAddedMilliseconds),
                null, StreamSourceFor(connection, type, id, reader.IsDBNull(4) ? null : reader.GetString(4)), ReadChannelMetadata(reader, 6));
            if (seenTitles.Add(channel.DisplayName.Trim().ToLowerInvariant())) rows.Add(channel);
        }
        return rows;
    }

    private static string DuplicateTitleKey(Channel item) =>
        item.DisplayName.Trim().ToLowerInvariant() + "|" + (item.Metadata.TryGetValue("year", out var year) ? year.Trim() : string.Empty);

    public IReadOnlyList<Channel> GetRecentlyAdded(ProviderAccount account, ProviderConnection? connection = null, int limit = 200, string? filter = null)
        => Enum.GetValues<CatalogItemType>()
            .SelectMany(type => GetRecentlyAdded(account, type, connection, limit, filter))
            .OrderByDescending(item => item.AddedAt)
            .ThenBy(item => item.Source.Kind.ToString(), StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

    public IReadOnlyList<Channel> GetFavorites(ProviderAccount account, CatalogItemType type, ProviderConnection? connection = null, int limit = 100, string? filter = null)
        => GetOrderedItems(account, type, connection, "EXISTS (SELECT 1 FROM favorites f WHERE f.account_id=items.account_id AND f.type=items.type AND f.item_id=items.id)", "(SELECT f.added_at FROM favorites f WHERE f.account_id=items.account_id AND f.type=items.type AND f.item_id=items.id) DESC, id ASC", limit, filter, artworkFirst: true);

    public IReadOnlyList<Channel> GetRecentlyPlayed(ProviderAccount account, CatalogItemType type, ProviderConnection? connection = null, int limit = 100, string? filter = null)
        => GetOrderedItems(account, type, connection, "visit_count > 0", "last_tuned_at DESC, id ASC", limit, filter, artworkFirst: true);

    public IReadOnlyList<Channel> GetRecentlyPlayed(ProviderAccount account, ProviderConnection? connection = null, int limit = 100, string? filter = null)
        => GetOrderedItemsAcrossTypes(account, connection, "items.visit_count > 0", "items.last_tuned_at DESC, items.type, items.id", limit, filter, artworkFirst: true);

    public IReadOnlyList<Channel> GetFavorites(ProviderAccount account, ProviderConnection? connection = null, int limit = 100, string? filter = null)
        => GetOrderedItemsAcrossTypes(account, connection,
            "EXISTS (SELECT 1 FROM favorites f WHERE f.account_id=items.account_id AND f.type=items.type AND f.item_id=items.id)",
            "(SELECT f.added_at FROM favorites f WHERE f.account_id=items.account_id AND f.type=items.type AND f.item_id=items.id) DESC, items.type, items.id", limit, filter, artworkFirst: true);

    public IReadOnlyList<Channel> GetWatched(ProviderAccount account, CatalogItemType type, ProviderConnection? connection = null, int limit = 100, string? filter = null)
    {
        if (type == CatalogItemType.Movie)
        {
            var nearEnd = MovieNearEndPredicate("p");
            return GetOrderedItems(account, type, connection,
                $"EXISTS (SELECT 1 FROM media_progress p WHERE p.account_id=items.account_id AND p.kind='movie' AND p.item_id=items.id AND (p.finished=1 OR ({nearEnd})))",
                "(SELECT p.updated_at FROM media_progress p WHERE p.account_id=items.account_id AND p.kind='movie' AND p.item_id=items.id) DESC, id ASC",
                limit, filter, artworkFirst: true);
        }
        if (type == CatalogItemType.Series)
            return GetOrderedItems(account, type, connection,
                "items.resume_ms=0 AND EXISTS (SELECT 1 FROM series_final_episode fe JOIN media_progress p ON p.account_id=fe.account_id AND p.kind='episode' AND p.item_id=fe.episode_id WHERE fe.account_id=items.account_id AND fe.series_id=items.id AND p.finished=1)",
                "(SELECT p.updated_at FROM series_final_episode fe JOIN media_progress p ON p.account_id=fe.account_id AND p.kind='episode' AND p.item_id=fe.episode_id WHERE fe.account_id=items.account_id AND fe.series_id=items.id) DESC, id ASC",
                limit, filter, artworkFirst: true);
        return Array.Empty<Channel>();
    }

    public IReadOnlyList<Channel> GetContinueWatching(ProviderAccount account, CatalogItemType type, ProviderConnection? connection = null, int limit = 100, string? filter = null)
        => GetOrderedItems(account, type, connection,
            type == CatalogItemType.Movie ? $"resume_ms > 0 AND NOT EXISTS (SELECT 1 FROM media_progress p WHERE p.account_id=items.account_id AND p.kind='movie' AND p.item_id=items.id AND {MovieNearEndPredicate("p")})" : "resume_ms > 0",
            "resume_updated_at DESC, id ASC", limit, filter, artworkFirst: true);

    public IReadOnlyList<Channel> GetContinueWatching(ProviderAccount account, ProviderConnection? connection = null, int limit = 50)
        => GetOrderedItemsAcrossTypes(account, connection,
            $"items.resume_ms > 0 AND items.type IN ('Movie','Series') AND (items.type!='Movie' OR NOT EXISTS (SELECT 1 FROM media_progress p WHERE p.account_id=items.account_id AND p.kind='movie' AND p.item_id=items.id AND {MovieNearEndPredicate("p")}))",
            "items.resume_updated_at DESC, items.type, items.id", limit, null, artworkFirst: true);

    private static string MovieNearEndPredicate(string alias) =>
        $"{alias}.duration_ms>0 AND {alias}.duration_ms>={MovieCompletion.MinimumTailDurationMilliseconds} AND {alias}.duration_ms-{alias}.resume_ms<=MIN({MovieCompletion.MaximumTailMilliseconds},{alias}.duration_ms*{MovieCompletion.TailShare.ToString(System.Globalization.CultureInfo.InvariantCulture)})";

    // Where an episode should start: its own saved position, never the series-wide one (which
    // belongs to whichever episode was played last). Finished or never-played episodes start at 0.
    public long GetEpisodeResumePosition(ProviderAccount account, string episodeId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT resume_ms FROM media_progress WHERE account_id=$a AND kind='episode' AND item_id=$id AND finished=0";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$id", episodeId);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
    }

    public long GetResumePosition(ProviderAccount account, CatalogItemType type, string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT resume_ms FROM items WHERE account_id=$a AND type=$type AND id=$id";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$id", id);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
    }

    public IReadOnlyList<Channel> GetSuggestions(ProviderAccount account, ProviderConnection? connection,
        IReadOnlySet<(CatalogItemType Type, string Id)> excluded, int limit = 20)
    {
        using var database = Open();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT type,id,category_id,title,artwork,extension,added_at,year,rating,genre,plot,[cast],size_bytes,estimated_size_bytes FROM items WHERE account_id=$a AND type IN ('Live','Movie','Series') ORDER BY type,id";
        command.Parameters.AddWithValue("$a", account.AccountId);
        using var reader = command.ExecuteReader();
        var selected = new PriorityQueue<Channel, double>();
        while (reader.Read())
        {
            var type = Enum.Parse<CatalogItemType>(reader.GetString(0));
            var id = reader.GetString(1);
            if (excluded.Contains((type, id))) continue;
            var rating = reader.IsDBNull(8) ? null : reader.GetString(8);
            var weight = double.TryParse(rating, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                ? Math.Clamp(value, 0, 10) + 1 : 1;
            // A weighted reservoir gives every catalog row a chance without keeping the full catalog in memory.
            var key = Math.Pow(Math.Max(Random.Shared.NextDouble(), double.Epsilon), 1 / weight);
            if (selected.Count >= limit && selected.TryPeek(out _, out var smallest) && key <= smallest) continue;
            Uri? artwork = Uri.TryCreate(reader.IsDBNull(4) ? null : reader.GetString(4), UriKind.Absolute, out var uri) ? uri : null;
            DateTimeOffset? added = reader.IsDBNull(6) || reader.GetInt64(6) == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6));
            var title = CleanTitle(reader.GetString(3));
            var extension = reader.IsDBNull(5) ? null : reader.GetString(5);
            var channel = new Channel(account.AccountId, id, reader.IsDBNull(2) ? null : reader.GetString(2),
                title, title, artwork, added, null, StreamSourceFor(connection, type, id, extension), ReadChannelMetadata(reader, 7));
            selected.Enqueue(channel, key);
            if (selected.Count > limit) selected.Dequeue();
        }
        return selected.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element).ToArray();
    }

    public void SetFavorite(ProviderAccount account, CatalogItemType type, string id, bool isFavorite)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = isFavorite
            ? "INSERT INTO favorites(account_id,type,item_id,added_at) VALUES($a,$type,$id,$now) ON CONFLICT(account_id,type,item_id) DO NOTHING; UPDATE items SET favourite=1, favourite_added_at=COALESCE(favourite_added_at,$now) WHERE account_id=$a AND type=$type AND id=$id"
            : "DELETE FROM favorites WHERE account_id=$a AND type=$type AND item_id=$id; UPDATE items SET favourite=0, favourite_added_at=NULL WHERE account_id=$a AND type=$type AND id=$id";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$id", id);
        if (isFavorite) command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void AddFavorite(ProviderAccount account, CatalogItemType type, string id) => SetFavorite(account, type, id, true);

    public void RemoveFavorite(ProviderAccount account, CatalogItemType type, string id) => SetFavorite(account, type, id, false);

    public bool IsFavorite(ProviderAccount account, CatalogItemType type, string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM favorites WHERE account_id=$a AND type=$type AND item_id=$id)";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$id", id);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    public bool ToggleFavorite(ProviderAccount account, CatalogItemType type, string id)
    {
        var isFavorite = !IsFavorite(account, type, id);
        if (isFavorite) AddFavorite(account, type, id);
        else RemoveFavorite(account, type, id);
        return isFavorite;
    }

    public void UpdateResumePosition(ProviderAccount account, CatalogItemType type, string id, long positionMilliseconds)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE items SET resume_ms=$position, resume_updated_at=$now WHERE account_id=$a AND type=$type AND id=$id";
        command.Parameters.AddWithValue("$position", Math.Max(0, positionMilliseconds));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, PlaybackProgress> GetEpisodeProgressForSeries(ProviderAccount account, string seriesId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT item_id,resume_ms,duration_ms,finished FROM media_progress WHERE account_id=$a AND kind='episode' AND series_id=$series";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$series", seriesId);
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<string, PlaybackProgress>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var resume = Math.Max(0, reader.GetInt64(1));
            var finished = reader.GetInt32(3) != 0;
            rows[reader.GetString(0)] = new(reader.GetString(0), finished ? PlaybackProgressState.Finished : resume > 0 ? PlaybackProgressState.InProgress : PlaybackProgressState.Unwatched,
                finished ? 0 : resume, reader.IsDBNull(2) ? null : Math.Max(0, reader.GetInt64(2)));
        }
        return rows;
    }

    public IReadOnlyDictionary<string, PlaybackProgress> GetPlaybackProgress(ProviderAccount account, string kind, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return new Dictionary<string, PlaybackProgress>(StringComparer.Ordinal);
        using var connection = Open();
        using var command = connection.CreateCommand();
        var keys = ids.Distinct(StringComparer.Ordinal).ToArray();
        var parameters = string.Join(",", keys.Select((_, index) => "$id" + index));
        command.CommandText = kind.Equals("series", StringComparison.OrdinalIgnoreCase)
            ? $"SELECT sp.series_id,mp.resume_ms,mp.duration_ms,mp.finished,i.resume_ms FROM series_playback sp LEFT JOIN media_progress mp ON mp.account_id=sp.account_id AND mp.kind='episode' AND mp.item_id=sp.last_episode_id AND mp.series_id=sp.series_id LEFT JOIN items i ON i.account_id=sp.account_id AND i.type='Series' AND i.id=sp.series_id WHERE sp.account_id=$a AND sp.series_id IN ({parameters})"
            : $"SELECT item_id,resume_ms,duration_ms,finished,NULL FROM media_progress WHERE account_id=$a AND kind=$kind AND item_id IN ({parameters})";
        command.Parameters.AddWithValue("$a", account.AccountId);
        if (!kind.Equals("series", StringComparison.OrdinalIgnoreCase)) command.Parameters.AddWithValue("$kind", kind.ToLowerInvariant());
        for (var index = 0; index < keys.Length; index++) command.Parameters.AddWithValue("$id" + index, keys[index]);
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<string, PlaybackProgress>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var fallbackResume = reader.IsDBNull(4) ? 0 : Math.Max(0, reader.GetInt64(4));
            var resume = reader.IsDBNull(1) ? fallbackResume : Math.Max(0, reader.GetInt64(1));
            var finished = !reader.IsDBNull(3) && reader.GetInt32(3) != 0;
            var duration = reader.IsDBNull(2) ? (long?)null : Math.Max(0, reader.GetInt64(2));
            rows[id] = new(id, finished ? PlaybackProgressState.Finished : resume > 0 ? PlaybackProgressState.InProgress : PlaybackProgressState.Unwatched,
                finished ? 0 : resume, duration);
        }
        return rows;
    }

    public SeriesEpisode? SelectResumeEpisode(ProviderAccount account, SeriesDetails details)
    {
        var progress = GetEpisodeProgressForSeries(account, details.Id);
        var last = GetSeriesPlayback(account, details.Id).EpisodeId;
        var inProgress = last is not null && progress.TryGetValue(last, out var lastProgress) && lastProgress.State == PlaybackProgressState.InProgress
            ? last : GetLastInProgressEpisodeId(account, details.Id);
        return SeriesEpisodeResolver.Resolve(details, progress.Where(pair => pair.Value.State == PlaybackProgressState.Finished)
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal), inProgress);
    }

    private string? GetLastInProgressEpisodeId(ProviderAccount account, string seriesId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT item_id FROM media_progress WHERE account_id=$a AND kind='episode' AND series_id=$series AND finished=0 AND resume_ms>0 ORDER BY updated_at DESC,item_id LIMIT 1";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$series", seriesId);
        return command.ExecuteScalar() as string;
    }

    public void RecordSeriesFinalEpisode(ProviderAccount account, string seriesId, string episodeId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        RecordSeriesFinalEpisode(connection, transaction, account.AccountId, seriesId, episodeId);
        transaction.Commit();
    }

    private static void RecordSeriesFinalEpisode(SqliteConnection connection, SqliteTransaction transaction, string accountId, string seriesId, string episodeId) =>
        Execute(connection, transaction, "INSERT INTO series_final_episode(account_id,series_id,episode_id) VALUES($a,$series,$episode) ON CONFLICT(account_id,series_id) DO UPDATE SET episode_id=excluded.episode_id",
            ("$a", accountId), ("$series", seriesId), ("$episode", episodeId));

    public void SaveProgress(ProviderAccount account, string kind, string itemId, string? seriesId, long resumeMs, long? durationMs, bool finished, string? seriesFinalEpisodeId = null)
    {
        kind = kind.ToLowerInvariant();
        if (kind is not ("movie" or "episode")) throw new ArgumentOutOfRangeException(nameof(kind));
        var duration = durationMs is > 0 ? durationMs : null;
        var position = duration is { } measuredDuration ? Math.Clamp(resumeMs, 0, measuredDuration) : Math.Max(0, resumeMs);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "INSERT INTO media_progress(account_id,kind,item_id,series_id,resume_ms,duration_ms,finished,updated_at) VALUES($a,$kind,$id,$series,$resume,$duration,$finished,$now) ON CONFLICT(account_id,kind,item_id) DO UPDATE SET series_id=excluded.series_id,resume_ms=excluded.resume_ms,duration_ms=COALESCE(excluded.duration_ms,media_progress.duration_ms),finished=CASE WHEN media_progress.kind='episode' THEN MAX(media_progress.finished,excluded.finished) ELSE excluded.finished END,updated_at=excluded.updated_at",
            ("$a", account.AccountId), ("$kind", kind), ("$id", itemId), ("$series", (object?)seriesId ?? DBNull.Value), ("$resume", finished ? 0 : position), ("$duration", (object?)duration ?? DBNull.Value), ("$finished", finished ? 1 : 0), ("$now", now));
        var saved = QueryProgressFinished(connection, transaction, account.AccountId, kind, itemId);
        if (kind == "movie")
            Execute(connection, transaction, "UPDATE items SET resume_ms=$resume,resume_updated_at=$now WHERE account_id=$a AND type='Movie' AND id=$id", ("$resume", saved ? 0 : position), ("$now", now), ("$a", account.AccountId), ("$id", itemId));
        else if (!string.IsNullOrEmpty(seriesId))
        {
            Execute(connection, transaction, "UPDATE items SET resume_ms=$resume,resume_updated_at=$now WHERE account_id=$a AND type='Series' AND id=$series", ("$resume", saved ? 0 : position), ("$now", now), ("$a", account.AccountId), ("$series", seriesId));
            Execute(connection, transaction, "INSERT INTO series_playback(account_id,series_id,last_episode_id,finished,updated_at) VALUES($a,$series,$id,$finished,$now) ON CONFLICT(account_id,series_id) DO UPDATE SET last_episode_id=excluded.last_episode_id,finished=excluded.finished,updated_at=excluded.updated_at", ("$a", account.AccountId), ("$series", seriesId), ("$id", itemId), ("$finished", saved ? 1 : 0), ("$now", now));
            if (!string.IsNullOrEmpty(seriesFinalEpisodeId))
                RecordSeriesFinalEpisode(connection, transaction, account.AccountId, seriesId, seriesFinalEpisodeId);
        }
        transaction.Commit();
    }

    public void MarkEpisodeWatched(ProviderAccount account, string seriesId, string episodeId) => SetEpisodeWatched(account, seriesId, episodeId, true);
    public void MarkEpisodeUnwatched(ProviderAccount account, string seriesId, string episodeId) => SetEpisodeWatched(account, seriesId, episodeId, false);

    private void SetEpisodeWatched(ProviderAccount account, string seriesId, string episodeId, bool watched)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "INSERT INTO media_progress(account_id,kind,item_id,series_id,resume_ms,duration_ms,finished,updated_at) VALUES($a,'episode',$episode,$series,0,NULL,$finished,$now) ON CONFLICT(account_id,kind,item_id) DO UPDATE SET series_id=excluded.series_id,resume_ms=0,finished=excluded.finished,updated_at=excluded.updated_at", ("$a", account.AccountId), ("$episode", episodeId), ("$series", seriesId), ("$finished", watched ? 1 : 0), ("$now", now));
        Execute(connection, transaction, "UPDATE series_playback SET finished=$finished,updated_at=$now WHERE account_id=$a AND series_id=$series AND last_episode_id=$episode", ("$finished", watched ? 1 : 0), ("$now", now), ("$a", account.AccountId), ("$series", seriesId), ("$episode", episodeId));
        Execute(connection, transaction, "UPDATE items SET resume_ms=CASE WHEN EXISTS(SELECT 1 FROM series_playback sp JOIN media_progress mp ON mp.account_id=sp.account_id AND mp.kind='episode' AND mp.item_id=sp.last_episode_id WHERE sp.account_id=$a AND sp.series_id=$series AND mp.finished=0) THEN (SELECT resume_ms FROM media_progress mp JOIN series_playback sp ON sp.account_id=mp.account_id AND sp.last_episode_id=mp.item_id WHERE mp.account_id=$a AND mp.kind='episode' AND mp.series_id=$series AND mp.finished=0) ELSE 0 END WHERE account_id=$a AND type='Series' AND id=$series", ("$a", account.AccountId), ("$series", seriesId));
        transaction.Commit();
    }

    private static bool QueryProgressFinished(SqliteConnection connection, SqliteTransaction transaction, string accountId, string kind, string itemId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT finished FROM media_progress WHERE account_id=$a AND kind=$kind AND item_id=$id";
        command.Parameters.AddWithValue("$a", accountId); command.Parameters.AddWithValue("$kind", kind); command.Parameters.AddWithValue("$id", itemId);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    public void RecordVisit(ProviderAccount account, CatalogItemType type, string id) =>
        RecordVisits(new[] { (account, type, id) });

    public void RecordVisits(IReadOnlyList<(ProviderAccount Account, CatalogItemType Type, string Id)> visits)
    {
        if (visits.Count == 0) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE items SET visit_count=visit_count+1,last_tuned_at=$now WHERE account_id=$a AND type=$type AND id=$id";
        var now = command.Parameters.Add("$now", SqliteType.Integer);
        var accountId = command.Parameters.Add("$a", SqliteType.Text);
        var itemType = command.Parameters.Add("$type", SqliteType.Text);
        var itemId = command.Parameters.Add("$id", SqliteType.Text);
        now.Value = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var visit in visits)
        {
            accountId.Value = visit.Account.AccountId;
            itemType.Value = TypeName(visit.Type);
            itemId.Value = visit.Id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public (string? EpisodeId, bool Finished) GetSeriesPlayback(ProviderAccount account, string seriesId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT last_episode_id,finished FROM series_playback WHERE account_id=$a AND series_id=$id";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$id", seriesId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetInt32(1) != 0) : (null, false);
    }

    public void UpdateSeriesPlayback(ProviderAccount account, string seriesId, string episodeId, bool finished)
    {
        var progress = GetEpisodeProgressForSeries(account, seriesId);
        progress.TryGetValue(episodeId, out var existing);
        SaveProgress(account, "episode", episodeId, seriesId,
            existing?.State == PlaybackProgressState.InProgress ? existing.ResumeMs : 0,
            existing?.DurationMs, finished);
    }

    private IReadOnlyList<Channel> GetOrderedItems(ProviderAccount account, CatalogItemType type, ProviderConnection? providerConnection, string predicate, string ordering, int limit, string? filter = null, bool useRecentlyAddedSortKey = false, bool artworkFirst = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var addedAt = useRecentlyAddedSortKey
            ? "MAX(added_at,CASE WHEN first_indexed_at > (SELECT MIN(first_indexed_at) + 300000 FROM items WHERE account_id=$a) THEN first_indexed_at ELSE 0 END)"
            : "added_at";
        var artworkOrdering = artworkFirst ? "CASE WHEN lower(artwork) LIKE 'http://%' OR lower(artwork) LIKE 'https://%' THEN 0 ELSE 1 END," : string.Empty;
        command.CommandText = $"SELECT id,category_id,title,artwork,extension,{addedAt},year,rating,genre,plot,[cast],size_bytes,estimated_size_bytes FROM items WHERE account_id=$a AND type=$type AND {predicate} AND ($filter IS NULL OR title LIKE $pattern ESCAPE '\\') ORDER BY {artworkOrdering}{ordering} LIMIT $limit";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        command.Parameters.AddWithValue("$filter", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : filter);
        command.Parameters.AddWithValue("$pattern", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : "%" + filter.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        using var reader = command.ExecuteReader();
        var rows = new List<Channel>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            Uri? artwork = Uri.TryCreate(reader.IsDBNull(3) ? null : reader.GetString(3), UriKind.Absolute, out var uri) ? uri : null;
            DateTimeOffset? added = reader.IsDBNull(5) || reader.GetInt64(5) == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));
            var title = CleanTitle(reader.GetString(2));
            var extension = reader.IsDBNull(4) ? null : reader.GetString(4);
            rows.Add(new(account.AccountId, id, reader.IsDBNull(1) ? null : reader.GetString(1), title, title, artwork, added, null, StreamSourceFor(providerConnection, type, id, extension), ReadChannelMetadata(reader, 6)));
        }
        return rows;
    }

    private IReadOnlyList<Channel> GetOrderedItemsAcrossTypes(ProviderAccount account, ProviderConnection? providerConnection, string predicate, string ordering, int limit, string? filter, bool artworkFirst = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var artworkOrdering = artworkFirst ? "CASE WHEN lower(items.artwork) LIKE 'http://%' OR lower(items.artwork) LIKE 'https://%' THEN 0 ELSE 1 END," : string.Empty;
        command.CommandText = $"SELECT items.type,items.id,items.category_id,items.title,items.artwork,items.extension,items.added_at,items.year,items.rating,items.genre,items.plot,items.[cast],items.size_bytes,items.estimated_size_bytes FROM items WHERE items.account_id=$a AND items.type IN ('Live','Movie','Series') AND {predicate} AND ($filter IS NULL OR items.title LIKE $pattern ESCAPE '\\') ORDER BY {artworkOrdering}{ordering} LIMIT $limit";
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        command.Parameters.AddWithValue("$filter", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : filter);
        command.Parameters.AddWithValue("$pattern", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : "%" + filter.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        using var reader = command.ExecuteReader();
        var rows = new List<Channel>();
        while (reader.Read())
        {
            var type = Enum.Parse<CatalogItemType>(reader.GetString(0));
            var id = reader.GetString(1);
            Uri? artwork = Uri.TryCreate(reader.IsDBNull(4) ? null : reader.GetString(4), UriKind.Absolute, out var uri) ? uri : null;
            DateTimeOffset? added = reader.IsDBNull(6) || reader.GetInt64(6) == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6));
            var title = CleanTitle(reader.GetString(3));
            var extension = reader.IsDBNull(5) ? null : reader.GetString(5);
            rows.Add(new(account.AccountId, id, reader.IsDBNull(2) ? null : reader.GetString(2), title, title, artwork, added, null,
                StreamSourceFor(providerConnection, type, id, extension), ReadChannelMetadata(reader, 7)));
        }
        return rows;
    }

    private SqliteConnection Open() { var connection = new SqliteConnection(_connectionString); connection.Open(); return connection; }
    private static IReadOnlyDictionary<string, string> ReadChannelMetadata(SqliteDataReader reader, int start)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (index, key) in new[] { (0, "year"), (1, "rating"), (2, "genre"), (3, "plot"), (4, "cast") })
            if (!reader.IsDBNull(start + index)) metadata[key] = reader.GetString(start + index);
        var size = reader.GetOrdinal("size_bytes");
        if (!reader.IsDBNull(size)) metadata["size_bytes"] = reader.GetInt64(size).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var estimated = reader.GetOrdinal("estimated_size_bytes");
        if (!reader.IsDBNull(estimated)) metadata["estimated_size_bytes"] = reader.GetInt64(estimated).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return metadata;
    }
    private static StreamSource StreamSourceFor(ProviderConnection? connection, CatalogItemType type, string id, string? extension)
    {
        var directUri = connection is null ? null : type switch
        {
            CatalogItemType.Movie => new Uri(StreamUrlBuilder.Vod(connection.Endpoint, connection.Username, connection.Password, id, extension)),
            CatalogItemType.Series => new Uri(StreamUrlBuilder.Series(connection.Endpoint, connection.Username, connection.Password, id, extension)),
            _ => new Uri(StreamUrlBuilder.Live(connection.Endpoint, connection.Username, connection.Password, id, extension)),
        };
        return new StreamSource(id, StreamKindFor(type), extension, directUri);
    }
    private static void AddBrowseParameters(SqliteCommand command, ProviderAccount account, CatalogItemType type, string? groupId, string? filter)
    {
        command.Parameters.AddWithValue("$a", account.AccountId);
        command.Parameters.AddWithValue("$type", TypeName(type));
        command.Parameters.AddWithValue("$cat", (object?)groupId ?? DBNull.Value);
        command.Parameters.AddWithValue("$filter", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : filter);
        command.Parameters.AddWithValue("$pattern", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : "%" + filter.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
    }
    private static string TypeName(CatalogItemType type) => type.ToString();
    private static string DefaultExtension(CatalogItemType type) => type == CatalogItemType.Live ? "ts" : "mp4";
    private static StreamKind StreamKindFor(CatalogItemType type) => type switch
    {
        CatalogItemType.Movie => StreamKind.Movie,
        CatalogItemType.Series => StreamKind.Series,
        _ => StreamKind.Live,
    };
    private static void Execute(SqliteConnection c, SqliteTransaction t, string sql, params (string Name, object? Value)[] values)
    { using var cmd = c.CreateCommand(); cmd.Transaction = t; cmd.CommandText = sql; foreach (var (name,value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value); cmd.ExecuteNonQuery(); }

    public void Dispose()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }
}
