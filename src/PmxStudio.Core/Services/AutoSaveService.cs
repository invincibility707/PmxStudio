using PmxStudio.Core.IO;
using PmxStudio.Core.Models;

namespace PmxStudio.Core.Services;

public sealed class AutoSaveService : IDisposable
{
    private readonly string _backupDir;
    private readonly string _lockFile;
    private readonly System.Threading.Timer? _timer;
    private Func<PmxDocument?>? _documentProvider;
    private volatile int _isSaving;

    public string BackupDirectory => _backupDir;
    public event Action<string>? BackupSaved;

    public AutoSaveService(string? customDirectory = null, TimeSpan? interval = null)
    {
        _backupDir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PmxStudio", "AutoSave");
        Directory.CreateDirectory(_backupDir);
        _lockFile = Path.Combine(_backupDir, "session.lock");

        if (interval.HasValue && interval.Value > TimeSpan.Zero)
        {
            _timer = new System.Threading.Timer(_ => TryBackupNow(), null, interval.Value, interval.Value);
        }
    }

    public void Attach(Func<PmxDocument?> documentProvider)
    {
        _documentProvider = documentProvider;
        try { File.WriteAllText(_lockFile, $"{Environment.ProcessId}|{DateTime.Now:O}"); } catch { }
    }

    public string? FindRecoverableBackup()
    {
        if (!File.Exists(_lockFile)) return null;
        return Directory.EnumerateFiles(_backupDir, "autosave_*.pmx")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    public string? TryBackupNow()
    {
        var doc = _documentProvider?.Invoke();
        if (doc == null || !doc.IsDirty || doc.Vertices.Length == 0)
            return null;

        if (Interlocked.Exchange(ref _isSaving, 1) == 1)
            return null;

        try
        {
            var snapshot = doc.DeepClone();
            string safeName = string.IsNullOrWhiteSpace(snapshot.Info.Name) ? "untitled" : snapshot.Info.Name;
            foreach (char c in Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, '_');
            if (safeName.Length > 32) safeName = safeName[..32];

            string target = Path.Combine(_backupDir, $"autosave_{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.pmx");
            PmxWriter.WriteFileAtomic(snapshot, target);

            // Keep only the latest 5 backups
            foreach (string old in Directory.EnumerateFiles(_backupDir, "autosave_*.pmx")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(5))
            {
                try { File.Delete(old); } catch { }
            }

            BackupSaved?.Invoke(target);
            return target;
        }
        catch
        {
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _isSaving, 0);
        }
    }

    public void MarkCleanExit()
    {
        try
        {
            if (File.Exists(_lockFile)) File.Delete(_lockFile);
        }
        catch { }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        MarkCleanExit();
    }
}
