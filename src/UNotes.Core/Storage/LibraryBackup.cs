using System.Globalization;
using Microsoft.Data.Sqlite;

namespace UNotes.Core.Storage;

/// <summary>
/// Point-in-time copies of library.db, taken before installing or leaving a pre-release build
/// so a bad build can never cost the user their notebooks.
/// </summary>
public static class LibraryBackup
{
    public const int MaxBackups = 3;
    private const string Prefix = "library-";

    /// <summary>Returns the backup path, or null when there is no library yet. Safe while the app has it open.</summary>
    public static string? Create(string libraryPath, string backupDirectory, string fromVersion)
    {
        if (!File.Exists(libraryPath)) return null;
        Directory.CreateDirectory(backupDirectory);

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        string target = Path.Combine(backupDirectory, $"{Prefix}{stamp}-v{fromVersion}.db");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = libraryPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // Unlike a file copy, this includes pages still in the WAL.
            command.CommandText = "VACUUM INTO $target;";
            command.Parameters.AddWithValue("$target", target);
            command.ExecuteNonQuery();
        }

        foreach (string old in Directory.GetFiles(backupDirectory, $"{Prefix}*.db")
                     .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                     .Skip(MaxBackups))
        {
            try { File.Delete(old); } catch (IOException) { }
        }
        return target;
    }
}
