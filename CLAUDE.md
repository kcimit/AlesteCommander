# Aleste Commander

A Double Commander-like file manager in .NET 10 WPF. `README.md` describes the program for users; this file holds what is needed
to work on it. Branch `main` with all versions and tags stays on this PC.
The public repository `github.com/kcimit/AlesteCommander` (remote `github`) gets whole states as commits of the branch `public`: never push `main` or tags.

- Build and test with `dotnet build AlesteCommander.slnx -c Release` and `dotnet test -c Release`.
- Try the program only with `--config <temporary directory>`; the user's real settings are in `%APPDATA%\AlesteCommander`.
- Double Commander and its settings are only read, never changed. On this PC it is the portable copy `C:\utils\Double Commander`
  with its settings in `settings`, on the other PC `C:\Program Files\Double Commander` with `%APPDATA%\doublecmd`.
- Before overwriting the user's files, look at them first.

## Helper programs

`%COMMANDER_PATH%` is the folder of `AlesteCommander.exe`. Toolbar buttons expect their programs in its `Programs`, so do not delete
`src\AlesteCommander\bin`. If it is gone, or for another configuration, copy them again:

```powershell
robocopy 'C:\utils\Double Commander\Programs' 'src\AlesteCommander\bin\Release\net10.0-windows\Programs' /E /XD JPEGView TeraCopy SetExifDate NASR UnzipFromList
```

The user works with the published copy in `C:\utils\AlesteCommander`, which has its own `Programs`. To renew it, the program must be closed:

```powershell
dotnet publish src/AlesteCommander -c Release -o C:\utils\AlesteCommander
```

Before renewing it, raise `<Version>` in `Directory.Build.props` and write the changes for the user at the top of `CHANGELOG.md` (a test compares
the two): the last number for corrections, the middle one for anything new. Its commit gets the tag `v` with the version. The user sees the version in the title of the settings window and with `cm_About`; the title of the main window is only the location, as the user wants it on the taskbar.

The import puts CompareNames, Nasr and V4k into one menu button "Helpers" (`GroupHelpers` in `DoubleCommanderImport.cs`); the other
programs keep their own buttons. The icons of the built-in helpers come with the program (`src\AlesteCommander\Icons`), and `UseBuiltInTools` in `AppSettings.cs`
points old settings to them, such as `plugins\lua\Compare by similar names.ico` of Double Commander. `Programs.other-pc` in `bin\Debug` is
the older copy from the other PC, with the Mp3tag and TeraCopy settings from there.

| Program | State | Code |
| --- | --- | --- |
| CompareNames | built in: `cm_CompareNames` | `Core/Search/FileMatcher.cs`, `Dialogs/CompareNamesWindow.cs` |
| UnzipFromList | built in: `cm_UnzipEach` | `UnzipEachAsync` in `MainWindow.Commands.cs`, `ExtractOperation` |
| Nasr, on a directory | built in: `cm_RenameSets` | `Core/Rename/PictureSets.cs` |
| Nasr, with a file list (`%L`) | built in: `cm_PadNumbers` | `PictureSets.PadNumbers` |
| V4k | built in: `cm_DownloadedSet` | `Core/Rename/DownloadedSet.cs`, `Dialogs/DownloadedSetDialog.cs` |
| TeraCopy | dropped: the internal copier verifies (`TransferOperation.Verify`, `CopyCheck.cs`) | `DroppedPrograms` in `DoubleCommanderImport.cs` |
| JPEGView | dropped: the internal viewer replaced it | the same |
| SetDateFromExif | dropped: PhotoCommand replaced it | |
| PhotoCommand | external on purpose, goes along with its binaries | |
| PackViewer (`ImagePackViewer`) and all others | external | |

The sources of the home-made tools are in `C:\Projects\_Small` (UnzipFromList in `UnzipList`), those of PackViewer in `C:\Projects\PackViewer`.
The built-in versions were compared with them in December 2026. When a tool changes there, compare again and extend the tests first.
Deliberate differences:

- **CompareNames**: contents are really compared (the tool only compares sizes), and a name that is only an extension (`.gitignore`)
  matches nothing else. Upper and lower case count in some of its rules; that is as in the tool.
- **UnzipFromList**: a zip whose extraction had errors or skipped entries is kept, all others are **deleted for good** as in the tool.
- **Nasr on a directory**: goes on after errors and lists them; a directory `images` is deleted only when it is empty.
- **Nasr with files**: of names like `set (9).jpg` the closing bracket stays, and in `set-1-2.jpg` only the last number counts. The tool drops
  the bracket and joins the numbers.
- **V4k**: takes the marked files instead of asking for them, asks before it overwrites, does not touch the clipboard.

## How the code is written

- `src/AlesteCommander.Core`: everything without UI. `src/AlesteCommander`: WPF, dark theme (`ThemeMode="Dark"`, `Theme.xaml`).
  Both have `InternalsVisibleTo AlesteCommander.Tests`.
- No menu: every action is a command `cm_…` registered in `MainWindow.Commands.cs`, reachable by key, toolbar, palette (Shift+F12),
  command line and scripts. Names follow Double Commander.
- MVVM for settings, search, multi-rename, synchronize and compare (`ViewModels`, tested without windows through `FakeHost` and
  `FakeDialogs`). Other dialogs are built in C# with the helpers in `Dialogs/Ui.cs`, not in XAML.
- File operations derive from `FileOperation` (progress, pause, cancel, questions through `IOperationPrompts`) and run on their own
  STA thread. Paths go through `PathUtil.Extended` before they reach Windows, because of long paths and of names that end in a dot
  or a space. Typed paths go through `PathUtil.Full`/`FromInput`, never `Path.GetFullPath`.
- The window must never wait for the disk or the network: listings, drive labels, icons and watchers of remote paths run in the
  background (`PathUtil.IsRemote` tells which paths are remote without asking the network). What runs at every letter that is typed asks the disk for nothing:
  the preview of multi-rename uses the names that were read before (`Core/Rename/TakenNames.cs`), and they are read again right before renaming.
- Esc closes an open list before the window: `Ui.EscapeIsForList`. It finds a popup only when that stands in the window like any other control, so add it to a panel.
- Lines in a `TextDocument` are replaced as a whole and never changed, because the compare window shows and searches the old comparison until the next one is ready.
- Lists of drives come from `Drives.All()`, which leaves out the letters that the program has given to network directories itself. It knows them by the beginning of their
  target, `\??\Unc\` (`Drives.OwnTarget`): `subst` writes `UNC`, and the drives of the user must stay visible.
- Markdown in the viewer: `Core/Markdown` reads the text into blocks (its own parser, no package), `Controls/MarkdownView.cs` makes a `FlowDocument` of
  them. A text must not make the program connect anywhere just by being shown, so only local pictures are loaded, and links never start a file.
  Every change to the finished document lays all of it out again: change things together.
- Word documents: `Core/Markdown/DocxReader.cs` reads them into the same blocks, and the same view shows them, on white paper (`MarkdownView.Paper`
  replaces the colors of the theme): the user wants that, and many pictures have black lines and no background. Its EMF and WMF drawings are drawn by GDI
  (`Native/Metafile.cs`). A file can be made up: everything that goes deeper has a limit (`MaxDepth`), and so has what is unpacked.
- WPF ends the program with a message to itself, and that got lost once (December 2026, cause unknown): the process stayed without a window and locked its files.
  `App.EndWith` therefore ends it 5 seconds after the main window was closed and writes that into `errors.log`. So everything has to be saved before the window closes.
- F5 copies from the active panel, so that must be the one the user touched last: every new part of `FilePanel` that can be clicked calls `Activate`, and `SetActive` takes the focus along.
  Tab counts only once while it is held down (`IsHeld`).
- Keys of the viewer: whoever adds one in `ViewerWindow.HandleKey` or `ViewerControl.HandleKey` adds it to `Dialogs/ViewerKeys.cs` as well, which F1 shows
  there and in the main window.
- Comments in `descript.ion`: `\n` and `\\` have a meaning only in lines that end with the bytes 04 C2, the mark of Total Commander. Versions up to 0.5.1 wrote
  line breaks without it; those comments show `\n` as text until they are saved again.
- PDF: `Native/PdfFile.cs` calls the renderer of Windows (`Windows.Data.Pdf`) by the tables of its functions, because the usual reference would make
  the program 25 MB larger. It multiplies all sizes by the scale of the screen, and gives pictures only, no text. `Controls/PdfView.cs` shows the pages.
- Style: file-scoped namespaces, primary constructors, expression bodies, the `field` keyword, long lines allowed. Short doc
  comments in plain English that say why, not what.
- .NET keeps what it adds to an existing zip in memory, up to 2 GB, and loads what stands behind a removed entry. When the archive or the additions have
  256 MB or more (`ZipOperation.LargeZip`), entries are therefore taken out by moving the others together, and new files are written
  behind the old entries and `Core/Archives/ZipDirectory.cs` joins the tables of contents. Set the limit to 0 to send all tests through it.
- The lists behind `\\` (`Core/Files/Places.cs`) have paths such as `\\<Recycle Bin>`, which no computer can have. Their entries are no files for the other commands:
  `MayRun` in `MainWindow.Places.cs` stops those, and `FilePanel.SelectedOrCurrent` gives nothing in the bin and the uninstaller.
  They are no directories either: `FilePanel.Context().Directory` is null there, commands and parameters such as `%D` are refused, and only what shows its
  own directory (`DirectoryOrHome`: terminal, search) starts in the home directory. Rows of the bin are told apart by `FullPath`, because their names, the old paths, repeat. Tests give `RecycleBin.Folders` and
  `InstalledPrograms.Source` their own contents, because they must never touch the real ones.
- Lists of checksums (`Core/Files/Checksums.cs`) can be made up like any other file: names in them that lead to another computer than the list's own are only read after a question.
  Links can be made up as well: `Core/Files/Links.cs` follows them one by one and stops before another computer, so whatever the program finds by itself goes through it before it is opened,
  and is only opened when the answer is `PathEnd.There`. Operations that read many files derive from `FileReader`, which does that with one question for all (`LeaveOutLinks`, `ClosedLinks`; another one
  only when links lead on to more computers), keeps what it left out in `LeftOut`, which has to be shown, and waits only once for a computer that does not answer;
  others ask `Links.WhyClosed` for each file. A temporary file with a name that can be guessed is deleted before it is made, because it can be such a link, too. Targets are read with `NativeFind.LinkTarget`: `LinkTarget` of .NET leaves out the beginning of unusual ones.
  Windows takes `\??\` for `\\?\`, so `PathUtil.Full` writes it that way; whatever decides by `IsRemote` has to get its paths from there.
- A new command that gets a button goes into `DefaultSettings.Toolbar` and, for settings that exist already, into `AppSettings.AddNewButtons` with a higher `CurrentVersion`.
- Names are sorted by the keys of Windows (`FileSorter.KeyOf`), as in Double Commander. .NET has another order, in which `#recycle` comes after `_x`.
- Whoever renames files tells the panels (`FilePanel.Follow`, `IAppHost.RefreshPanels(renamed)`): search results are found again by their paths.
- Nothing the user has may be lost by an answer that was not meant for it. `TransferOperation.Resolve` therefore asks again, whatever the policy says, about a target that the same operation
  has put there itself (`_arrived`: search results of one name) or that is not as it was compared (`Known`, for synchronize). An existing file is replaced by a finished copy that was written beside it
  (`ReplaceWhole`) and takes over the date of creation, the compression and the rights of the old one (`TakeOver`). The other names of a file with several hard links keep the old contents then.
  An old file that can only be written into (`WhyRisky`: encrypted, in use, nothing may be deleted there, no room) is lost when that fails, so the user is asked first, even after "Overwrite all".
  For small files (`LargeFile`) it is not found out before whether they are in use: they are written into from the finished copy, and that one stays and is named when it does not arrive completely (`_rescued`).
  A moved file is deleted only when it is still as it was copied. One file can have two paths that nobody can tell from others (two shares of a server, or a drive through Linux) and would be deleted as its own copy:
  a temporary file in the one directory shows whether it is in the other as well (`Look`). `Hold` is a second guard without effect through Linux: a file that is open there can be deleted. This was tried with `\\wsl$` and `\\wsl.localhost`, two names for one directory; Windows refuses the drives below `\\wsl.localhost\…\mnt`. Files that a zip holds already are asked about like others (`PackOperation.Policy`), and what replaces an archive or the settings is written to the drive first (`FileCopy.Flush`).
- When directories are compared, files behind a link on the other side are not missing but "not compared" (`SyncEntry.Problem`), and nothing is proposed for them.
- Other programs save files of the user in the temporary directory of opened archives ("Save as" begins there), so it is only deleted after `MayDeleteStrays` in `MainWindow.xaml.cs`.
- When Windows shuts down, WPF closes all windows and ignores `Cancel`. Whatever asks before closing has to be in `MainWindow.Unfinished` as well, which refuses the shutdown and then asks.
- No third-party runtime packages. libarchive is called through `Core/Archives/LibArchive.cs`.

## Tests

- They take about a minute. UI tests open the real main window at x = -20000 in their own temporary configuration
  (`[Collection("ui")]`, one STA thread). `ALESTE_SHOTS=<dir>` saves pictures of the windows.
- That thread has a desktop of its own that nobody sees (`UiThread.Hide` in `UiSupport.cs`), so the windows never take the keyboard from the user, and several test runs can go at once.
  Programs that a test starts do not open there: start none that shows a window (`conhost.exe --headless` runs a console program without one).
- The user works on this PC meanwhile: after a change, run only the tests it affects (`--filter`), and all of them once at the end.
- Some return early, and so pass, where the PC lacks what they need: the administrative share `\\localhost\c$` (network paths,
  cross-volume moves) or permission to create symbolic links (developer mode).
- `The_window_does_not_wait_for_a_computer_that_is_switched_off` uses the documentation address `192.0.2.1`, where nobody answers.
- `Questions_are_answered_by_letters_but_not_by_a_key_that_is_still_down` fails when Ctrl, Shift or Alt is really held down at that moment.
- The same is true for other window tests that press keys, such as `Editor_changes_no_line_ends_of_other_lines`: do not type while they run.
- `Viewer_shows_steps_through_and_zooms_images` failed once in a full run on this PC and passed in all later ones; the reason is not known.

## Decisions of the user

Same function keys, two panels, colors and columns as Double Commander; no brief view; of the attributes only "hidden" and
"write protected" are shown. No menu; everything is set in the settings window. PowerShell scripts instead of Lua.
`%COMMANDER_PATH%` points to Aleste Commander's own folder. Own small tools are built in, except PhotoCommand; other programs are copied.
Camera raw files in the viewer, a built-in side-by-side compare, and the `\\` button opens a page with Linux, Network, Recycle Bin, This PC and Uninstaller as in Double Commander, without its FTP.

## Open points

Not checked yet:

- moving to a drive mounted in a directory (only a symbolic link to a network share stood in for it),
- the terminal (F9, Shift+Enter) in a network directory in the real window (only the command it gets was checked),
- a real shutdown of Windows with unsaved texts, and files dropped by another program (only the events were raised),
- a phone or camera under "This PC" (none was connected), a real uninstaller to its end, and restoring from the real recycle bin (only made-up ones were used),
- opening a Linux distribution from the start page (both were stopped, and opening one starts it),
- editing a file from a zip with Word or another real program (only the copy was changed directly),
- unlocking a BitLocker drive to the end (`Native/BitLocker.cs`): the window of Windows was opened for a real drive and cancelled, but no password was entered.

Known limits:

- A saved tab on a drive that is still locked at the start gives an error and moves to another directory; the password is only asked for when a drive is opened.
- Actions that you start yourself on a share that does not answer, such as copying to it, can still make the window wait.
- `.cmd` and `.bat` toolbar programs cannot start in a network directory, because cmd.exe cannot; the command line and the terminal
  work around this with a temporary drive letter. That of the command line (`Native/NetworkDrive.cs`) stays until the program ends, because a document that a command
  has opened is still used by that letter. When Aleste Commander is closed before the other program, the other program loses it.
- A drive button returns to the last directory of that drive in the first tab that has one, not necessarily in the current tab.
- Verifying compares the contents of files, not their alternate data streams.
- Not included at all: extracting RAR and 7z archives that have a password, brief and thumbnail views, FTP, typing in the compare
  window, Double Commander plugins, Lua scripts.
