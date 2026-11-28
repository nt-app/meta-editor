using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MetaEditor.App.Services;
using MetaEditor.Core;
using MetaEditor.Core.Bulk;
using Microsoft.UI.Xaml.Controls;

namespace MetaEditor.App.ViewModels;

/// <summary>Outcome of a bulk edit, by number of files.</summary>
public sealed record BulkResult(int Changed, int Unchanged, int Skipped);

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly HashSet<string> FolderExtensions = new(
        MetadataService.DocumentExtensions.Concat(["txt", "md", "csv"]), StringComparer.OrdinalIgnoreCase);

    private const int FolderLimit = 5000;

    private readonly SemaphoreSlim _loadGate = new(4);
    private IReadOnlyList<DocumentItem> _selection = [];

    public ObservableCollection<DocumentItem> Documents { get; } = [];

    [ObservableProperty]
    public partial EditorViewModel? Editor { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocuments))]
    public partial bool IsEmpty { get; set; } = true;

    public bool HasDocuments => !IsEmpty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsaved), nameof(UnsavedText))]
    [NotifyCanExecuteChangedFor(nameof(SaveAllCommand))]
    public partial int UnsavedFiles { get; set; }

    public bool HasUnsaved => UnsavedFiles > 0;

    public string UnsavedText => Loc.Plural("UnsavedFiles", UnsavedFiles);

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    /// <summary>Raised to show a short message to the user.</summary>
    public event Action<string, InfoBarSeverity>? Notification;

    /// <summary>Raised after new documents were added; the window selects them.</summary>
    public event Action<IReadOnlyList<DocumentItem>>? DocumentsAdded;

    /// <summary>Raised when the bulk edit dialog should be shown.</summary>
    public event Action? BulkEditRequested;

    public void Notify(string message, InfoBarSeverity severity) => Notification?.Invoke(message, severity);

    public void RequestBulkEdit() => BulkEditRequested?.Invoke();

    /// <summary>
    /// Applies a bulk edit as unsaved changes. Every file gets its own value in the random modes.
    /// Files that are loading, being saved, or cannot take the value are skipped; files that already have the
    /// value are counted as unchanged.
    /// </summary>
    public BulkResult ApplyBulkEdit(IReadOnlyList<DocumentItem> documents, BulkEditRequest request)
    {
        var generator = new BulkValueGenerator(request);
        int changed = 0, unchanged = 0, skipped = 0;
        foreach (var doc in documents)
        {
            // A save in progress ends with Loaded(), which would discard edits made meanwhile.
            var change = doc.State == DocumentState.Ready && !doc.IsSaving && doc.Metadata is { } metadata
                ? BulkEdit.Plan(metadata, doc.CustomProperties, request, generator.Next())
                : null;
            if (change is null)
            {
                skipped++;
                continue;
            }

            bool different;
            if (change.CustomProperties is { } custom)
            {
                var before = doc.CustomProperties;
                doc.SetCustomProperties(custom);
                different = !before.SequenceEqual(doc.CustomProperties);
            }
            else
            {
                var before = doc.Value(change.Key!);
                doc.SetValue(change.Key!, change.Value);
                different = !DocumentItem.ValuesEqual(before, doc.Value(change.Key!));
            }

            if (different) changed++;
            else unchanged++;
        }

        UpdateUnsaved();
        RebuildEditor();
        return new BulkResult(changed, unchanged, skipped);
    }

    public IReadOnlyList<DocumentItem> Selection => _selection;

    public void Select(IReadOnlyList<DocumentItem> items)
    {
        _selection = items;
        HasSelection = items.Count > 0;
        RebuildEditor();
    }

    private void RebuildEditor()
    {
        Editor?.Dispose();
        Editor = _selection.Count == 0 ? null : new EditorViewModel(_selection, this);
    }

    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        var files = await Task.Run(() => Expand(paths).ToList());
        var added = new List<DocumentItem>();
        foreach (var file in files)
        {
            if (Documents.Any(d => string.Equals(d.Path, file, StringComparison.OrdinalIgnoreCase))) continue;
            var item = new DocumentItem(file);
            item.EditsChanged += (_, _) => UpdateUnsaved();
            item.Reloaded += OnDocumentReloaded;
            Documents.Add(item);
            added.Add(item);
        }

        IsEmpty = Documents.Count == 0;
        if (added.Count == 0)
        {
            // Already open: select the first of them.
            var existing = Documents.FirstOrDefault(d => files.Contains(d.Path, StringComparer.OrdinalIgnoreCase));
            if (existing is not null) DocumentsAdded?.Invoke([existing]);
            return;
        }

        DocumentsAdded?.Invoke(added);
        await Task.WhenAll(added.Select(LoadAsync));
    }

    private static IEnumerable<string> Expand(IEnumerable<string> paths)
    {
        var count = 0;
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                yield return Path.GetFullPath(path);
                continue;
            }

            if (!Directory.Exists(path)) continue;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.Hidden,
            };
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                if (!FolderExtensions.Contains(Path.GetExtension(file).TrimStart('.'))) continue;
                if (Path.GetFileName(file).StartsWith("~$", StringComparison.Ordinal)) continue;
                yield return file;
                if (++count >= FolderLimit) yield break;
            }
        }
    }

    private async Task LoadAsync(DocumentItem item)
    {
        await _loadGate.WaitAsync();
        try
        {
            var metadata = await Task.Run(() => MetadataService.Load(item.Path));
            item.Loaded(metadata);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            item.Failed(e.Message);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task ReloadAsync(DocumentItem item)
    {
        item.State = DocumentState.Loading;
        if (_selection.Contains(item)) RebuildEditor();
        await LoadAsync(item);
    }

    private void OnDocumentReloaded(object? sender, EventArgs e)
    {
        if (sender is DocumentItem item && _selection.Contains(item)) RebuildEditor();
        UpdateUnsaved();
    }

    private void UpdateUnsaved() => UnsavedFiles = Documents.Count(d => d.HasChanges);

    public void Remove(IReadOnlyList<DocumentItem> items)
    {
        foreach (var item in items.ToList())
        {
            item.Reloaded -= OnDocumentReloaded;
            Documents.Remove(item);
        }

        IsEmpty = Documents.Count == 0;
        UpdateUnsaved();
    }

    public void Clear() => Remove(Documents.ToList());

    [RelayCommand(CanExecute = nameof(HasUnsaved))]
    private async Task SaveAllAsync() => await SaveAsync(Documents.ToList());

    /// <summary>Saves every document with pending edits. Returns true when all of them were saved.</summary>
    public async Task<bool> SaveAsync(IReadOnlyList<DocumentItem> documents)
    {
        var targets = documents.Where(d => d.HasChanges && d.Metadata is not null && !d.IsSaving).ToList();
        if (targets.Count == 0) return true;

        var options = AppSettings.Current.SaveOptions;
        var saved = 0;
        DocumentItem? failed = null;
        foreach (var doc in targets)
        {
            doc.IsSaving = true;
            var metadata = doc.Metadata!;
            var changes = doc.BuildChanges();
            try
            {
                var result = await Task.Run(() => MetadataService.Save(metadata, changes, options));
                doc.Loaded(result.Metadata);
                saved++;
            }
            catch (MetadataSaveException e)
            {
                doc.ErrorKind = e.Kind;
                doc.Error = Loc.TryGet("Error." + e.Kind) ?? e.Message;
                failed ??= doc;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                doc.ErrorKind = SaveErrorKind.Unknown;
                doc.Error = e.Message;
                failed ??= doc;
            }
            finally
            {
                doc.IsSaving = false;
            }
        }

        UpdateUnsaved();
        if (failed is not null)
        {
            if (_selection.Contains(failed)) RebuildEditor();
            Notify(Loc.Format("SaveFailed", failed.FileName), InfoBarSeverity.Error);
        }
        else if (saved > 0)
        {
            Notify(Loc.Plural("Saved", saved), InfoBarSeverity.Success);
        }

        return failed is null;
    }
}
