# Meta Editor

A Windows app for viewing and editing document properties — title, author, dates, custom fields and file
attributes — in PDF, Word, Excel, PowerPoint, OpenDocument, RTF and plain-text files.

[Русская версия](README.ru.md)

![Meta Editor with a PDF document open, light theme](docs/editor-light-en.png)

## What it does

- **Document properties.** Title, subject, keywords, comments, category, status, author, last saved by,
  manager, company, created / modified / printed dates, application, template, revision, editing time.
- **Custom properties** of type text, number, date or yes/no.
- **Several files at once.** Select files in the list and change a field for all of them. Fields whose
  values differ show “Multiple values” and stay untouched unless you type something.
- **Bulk edit** (`Ctrl+B`): set one property in all or the selected files — the same value for every file, a
  random date and time from a range, or a random whole number from a range (each file gets its own value).
  Works for standard and custom properties, and can remove a property everywhere.
- **Remove personal information** (author, last saved by, manager, company, template path) in one step, or
  clear all properties.
- **File properties for any file:** created, modified and last-opened times, read-only and hidden
  attributes, and the “downloaded from the internet” mark that Windows adds (with the address the file came
  from) — which you can remove.
- **Careful saving.** Files are written to a temporary copy and swapped in atomically; a file changed by
  another program since it was opened is not overwritten; permissions and alternate data streams are kept.
- Light and dark theme, English and Russian interface, drag and drop of files and folders, `Ctrl+S` to save.

![Three files selected: differing values show “Multiple values”](docs/batch-light-en.png)

![The Russian interface in the dark theme](docs/editor-dark-ru.png)

## Supported formats

| Format | Extensions | What is edited |
| --- | --- | --- |
| PDF | `.pdf` | Info dictionary and the XMP packet, kept in sync; custom Info entries |
| Office Open XML | `.docx` `.docm` `.dotx` `.xlsx` `.xlsm` `.xltx` `.xlsb` `.pptx` `.pptm` `.potx` `.ppsx` `.vsdx` | Core, extended (`app.xml`) and custom properties |
| OpenDocument | `.odt` `.ods` `.odp` `.odg` and templates | `meta.xml`, including user-defined properties |
| Rich Text Format | `.rtf` | `\info` group, `\userprops`, `\generator` |
| Office 97–2003 | `.doc` `.xls` `.ppt`, templates, `.vsd`, `.pub` | `SummaryInformation` and `DocumentSummaryInformation`; for `.doc` also the copies Word keeps in the document itself |
| Any other file | | File times, attributes and the internet mark; text files also show encoding, line endings and line count |

### PDF details

- Encrypted PDFs (RC4 40/128-bit, AES-128, AES-256) that open without a password — for example files that
  only restrict printing or editing — can be edited; the new values are encrypted the same way.
- Files with a damaged cross-reference table are repaired while reading.
- By default the file is **rewritten without earlier revisions**, so previous values of the properties do
  not remain inside it. You can switch to incremental updates in Settings. Digitally signed PDFs are always
  updated incrementally so that the signature still covers the signed revision.
- After writing, the file is read back and checked; if a full rewrite is not possible, the app falls back
  to an incremental update.

## Download

Get `MetaEditor-…-win-x64.zip` (or `win-arm64`) from the [Releases](https://github.com/ntappw/meta-editor/releases)
page, unzip it anywhere and run `MetaEditor.exe`. Nothing needs to be installed: .NET and the Windows App
SDK are included. Windows 10 version 2004 or later, or Windows 11.

The app is not code-signed yet, so Windows SmartScreen may warn on the first start: choose
**More info → Run anyway**.

## Building from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0); Visual Studio is optional.

```powershell
dotnet build MetaEditor.sln
dotnet test --project tests/MetaEditor.Core.Tests/MetaEditor.Core.Tests.csproj
dotnet run --project src/MetaEditor.App
dotnet publish src/MetaEditor.App -c Release -r win-x64 -o publish
```

| Folder | Contents |
| --- | --- |
| `src/MetaEditor.Core` | Format handlers and the save pipeline; no UI dependencies |
| `src/MetaEditor.App` | WinUI 3 desktop app (MVVM, CommunityToolkit.Mvvm) |
| `tests/MetaEditor.Core.Tests` | Round-trip tests; results are checked with PdfPig and the Open XML SDK |
| `tools` | Icon generator |

## Limitations

- Documents that need a password to open (PDF with an open password, password-protected Office files) show
  file properties only.
- Photo, audio and video metadata (EXIF, ID3 and similar) is not edited.
- In PDF files custom properties are stored as text; XMP attached to pages or images is left as it is.

## Privacy

The app works offline and sends nothing anywhere. Settings are stored in
`%LOCALAPPDATA%\MetaEditor\settings.json`; unexpected errors are written to
`%LOCALAPPDATA%\MetaEditor\errors.log`.

## License

Copyright © 2026 ntappw

Meta Editor is licensed under the [GNU General Public License, version 3](LICENSE) (`GPL-3.0-only`).
If you distribute a modified version, you must license it under the same terms. If you distribute
binaries, you must provide access to the corresponding source code as specified by GPLv3.
