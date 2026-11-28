using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MetaEditor.App.Services;
using MetaEditor.Core;
using Microsoft.UI.Xaml.Controls;

namespace MetaEditor.App.ViewModels;

public sealed record SectionViewModel(string Key, string Header, IReadOnlyList<FieldViewModel> Fields);

public sealed record FactItem(string Label, string Value);

public sealed record NoticeItem(InfoBarSeverity Severity, string Message, string? ActionText = null, Action? Action = null)
{
    public bool HasAction => ActionText is not null;
}

/// <summary>The property editor for the current selection (one or more files).</summary>
public sealed partial class EditorViewModel : ObservableObject, IDisposable
{
    private static readonly string[] GroupOrder =
        [PropertyGroups.Description, PropertyGroups.People, PropertyGroups.Dates, PropertyGroups.Origin];

    private readonly MainViewModel _main;

    public EditorViewModel(IReadOnlyList<DocumentItem> documents, MainViewModel main)
    {
        Documents = documents;
        _main = main;
        foreach (var d in documents) d.EditsChanged += OnEditsChanged;

        var ready = documents.Where(d => d.State == DocumentState.Ready && d.Metadata is not null).ToList();
        IsLoading = documents.Any(d => d.State == DocumentState.Loading);
        LoadError = documents.Count == 1 && documents[0].State == DocumentState.Failed ? documents[0].Error : null;

        if (ready.Count == documents.Count && ready.Count > 0)
        {
            BuildSections(ready);
            if (IsSingle) BuildSingle(ready[0]);
            else Notices.Add(new NoticeItem(InfoBarSeverity.Informational, Loc.Get("BatchHint"), Loc.Get("Bulk.Command"), main.RequestBulkEdit));
        }

        UpdateChanges();
    }

    public IReadOnlyList<DocumentItem> Documents { get; }

    public bool IsSingle => Documents.Count == 1;

    public bool IsMulti => Documents.Count > 1;

    public DocumentItem? Single => IsSingle ? Documents[0] : null;

    public bool IsLoading { get; }

    public string? LoadError { get; }

    public bool HasLoadError => LoadError is not null;

    public bool IsReady => !IsLoading && !HasLoadError;

    public string Title => IsSingle ? Documents[0].FileName : Loc.Plural("FilesSelected", Documents.Count);

    public string Subtitle
    {
        get
        {
            if (!IsSingle) return string.Join("  ", Documents.Select(d => d.Badge).Distinct());
            var d = Documents[0];
            var parts = new List<string> { d.FormatLabel };
            if (d.Metadata?.Format.Version is { } v) parts[0] += " " + v;
            if (d.Metadata?.Facts.FirstOrDefault(f => f.Key == FactKeys.Pages) is { } pages)
                parts.Add(Loc.Get("Fact.pages") + ": " + pages.Value);
            if (d.Metadata is not null) parts.Add(d.SizeText);
            return string.Join("  ·  ", parts);
        }
    }

    public string Badge => IsSingle ? Documents[0].Badge : Documents.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    public FormatFamily Family => IsSingle ? Documents[0].Family : FormatFamily.Other;

    public string Folder => IsSingle ? Documents[0].Folder : string.Empty;

    public ObservableCollection<SectionViewModel> Sections { get; } = [];

    public ObservableCollection<NoticeItem> Notices { get; } = [];

    public bool HasNotices => Notices.Count > 0;

    public bool HasSections => Sections.Count > 0;

    public ObservableCollection<FactItem> Facts { get; } = [];

    public CustomPropertiesViewModel? Custom { get; private set; }

    public bool HasCustom => Custom is not null;

    public bool ShowCustomMultiNote { get; private set; }

    public SectionViewModel? FileSection { get; private set; }

    public bool HasFileSection => FileSection is not null;

    public bool HasFacts => Facts.Count > 0;

    public bool CanEditContent => Documents.Any(d => d.Metadata?.CanWriteContent == true && d.Metadata.Properties.Any(p => !PropertyKeys.IsFileSystem(p.Key)));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges), nameof(ChangesText))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(RevertCommand))]
    public partial int ChangeCount { get; set; }

    public bool HasChanges => ChangeCount > 0;

    public string ChangesText => Loc.Plural("Unsaved", ChangeCount);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaving { get; set; }

    private void BuildSections(IReadOnlyList<DocumentItem> docs)
    {
        var first = docs[0].Metadata!;
        bool InAll(PropertyDefinition def) => docs.All(d => d.Metadata!.FindProperty(def.Key) is { } other && other.Type == def.Type);

        foreach (var group in GroupOrder)
        {
            var fields = first.Properties
                .Where(p => p.Group == group && InAll(p))
                .Select(p => new FieldViewModel(p, docs))
                .ToList();
            if (fields.Count > 0)
                Sections.Add(new SectionViewModel(group, Loc.Get("Section." + group), fields));
        }

        var fileFields = first.Properties
            .Where(p => p.Group == PropertyGroups.FileSystem && InAll(p))
            .Select(p => new FieldViewModel(p, docs))
            .ToList();
        if (fileFields.Count > 0)
            FileSection = new SectionViewModel(PropertyGroups.FileSystem, Loc.Get("Section.file"), fileFields);

        if (docs.Count == 1 && first.SupportsCustomProperties)
            Custom = new CustomPropertiesViewModel(docs[0]);
        ShowCustomMultiNote = docs.Count > 1 && docs.All(d => d.Metadata!.SupportsCustomProperties);
    }

    private void BuildSingle(DocumentItem doc)
    {
        var meta = doc.Metadata!;
        foreach (var n in meta.Notices)
        {
            var text = Loc.TryGet("Notice." + n.Code);
            if (text is null) continue;
            Notices.Add(new NoticeItem(Severity(n.Severity), string.Format(System.Globalization.CultureInfo.CurrentCulture, text, n.Detail)));
        }

        if (meta.Facts.FirstOrDefault(f => f.Key == FactKeys.Revisions) is { } revisions && meta.CanWriteContent)
        {
            var key = AppSettings.Current.PdfRemoveRevisions ? "Notice.pdf.revisions" : "Notice.pdf.revisionsKept";
            Notices.Add(new NoticeItem(InfoBarSeverity.Informational, Loc.Format(key, revisions.Value)));
        }

        if (doc.Error is { } error)
        {
            var reload = doc.ErrorKind == SaveErrorKind.ChangedOnDisk;
            Notices.Insert(0, new NoticeItem(InfoBarSeverity.Error, error,
                reload ? Loc.Get("Reload") : null,
                reload ? () => _ = _main.ReloadAsync(doc) : null));
        }

        foreach (var f in meta.Facts)
            Facts.Add(new FactItem(Loc.Get("Fact." + f.Key), Formatting.Fact(f.Value)));
        Facts.Add(new FactItem(Loc.Get("Fact.size"), $"{doc.SizeText} ({meta.Length.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)})"));
        Facts.Add(new FactItem(Loc.Get("Fact.location"), doc.Folder));
    }

    private static InfoBarSeverity Severity(NoticeSeverity severity) => severity switch
    {
        NoticeSeverity.Error => InfoBarSeverity.Error,
        NoticeSeverity.Warning => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Informational,
    };

    private void OnEditsChanged(object? sender, EventArgs e) => UpdateChanges();

    private void UpdateChanges() => ChangeCount = Documents.Sum(d => d.ChangeCount);

    /// <summary>Re-reads all field values from the documents after a bulk change.</summary>
    public void RefreshFields()
    {
        foreach (var s in Sections)
            foreach (var f in s.Fields) f.Refresh();
        if (FileSection is not null)
            foreach (var f in FileSection.Fields) f.Refresh();
        Custom?.Reload();
        UpdateChanges();
    }

    private bool CanSave() => HasChanges && !IsSaving;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        IsSaving = true;
        try
        {
            await _main.SaveAsync(Documents);
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasChanges))]
    private void Revert()
    {
        foreach (var d in Documents) d.RevertAll();
        RefreshFields();
    }

    [RelayCommand(CanExecute = nameof(CanEditContent))]
    private void RemovePersonal()
    {
        foreach (var d in Documents) d.RemovePersonalInformation();
        RefreshFields();
        _main.Notify(Loc.Get("RemovePersonalDone"), InfoBarSeverity.Informational);
    }

    [RelayCommand(CanExecute = nameof(CanEditContent))]
    private void ClearAll()
    {
        foreach (var d in Documents) d.ClearAllProperties();
        RefreshFields();
    }

    [RelayCommand(CanExecute = nameof(IsSingle))]
    private void OpenFile()
    {
        if (Single is { } d) Shell.Open(d.Path);
    }

    [RelayCommand(CanExecute = nameof(IsSingle))]
    private void ShowInFolder()
    {
        if (Single is { } d) Shell.ShowInFolder(d.Path);
    }

    [RelayCommand]
    private void CopyPath()
    {
        Shell.CopyText(string.Join(Environment.NewLine, Documents.Select(d => d.Path)));
        _main.Notify(Loc.Get("PathCopied"), InfoBarSeverity.Success);
    }

    public void Dispose()
    {
        foreach (var d in Documents) d.EditsChanged -= OnEditsChanged;
    }
}
