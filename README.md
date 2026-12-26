# Aleste Commander

A dual-panel file manager for Windows with the keys, colors and working style of Double Commander.
.NET 10, WPF, no third-party packages.

## Why another commander?

I used Double Commander for years and like how it works, but it was too slow for me. So I wrote my own, for my own daily use:

- **Fast first.** The window doesn't wait for slow disks or network drives: directories, icons and drive names load in the background. When the files of a computer in your own network come through a VPN, which can be much slower, the panel says so.
- **My own tools inside.** Over the years I had collected small helper programs. Now they are commands of the file manager itself.
  More importantly, I can build in whatever I need in the future.
- **A viewer for the formats I use often.** F3 shows images, camera raw files, PDF, Word and Markdown documents, and of course plain text, without starting another program.
- **Windows only.** No Linux, no macOS, no DOS. It can use what Windows offers directly, without compromises for other systems.
- **Portable.** It runs from its own folder without an installer, and can keep its settings there too. Even .NET can come along in that folder, so nothing has to be installed on the other PC.

It keeps the keys, colors and working style of Double Commander, and takes over its settings on the first start. It is made for the way
I work, so features I don't need are missing. If it suits you too, you are welcome to use it.

## Build and run

```powershell
dotnet run --project src/AlesteCommander -c Release
```

```powershell
dotnet publish src/AlesteCommander -c Release -o publish
```

This one needs .NET 10 on the PC. To make a folder that can be carried to any PC with 64-bit Windows 10 or 11, for example on a USB stick:

```powershell
.\Publish-Portable.ps1 -Folder D:\AlesteCommander
```

It brings .NET along in `dotnet` (about 175 MB) and keeps the settings in `config`, starting with a copy of yours. Programs for toolbar buttons can go into `Programs` in the same folder, with
`%COMMANDER_PATH%\Programs\…` as their path. Run the script again after adding one that needs .NET.

```powershell
dotnet test
```

`AlesteCommander.exe [--config directory] [left path] [right path]`

The title of the window, and so the taskbar, shows only the location. The version stands in the title of the settings window, and `cm_About` shows it with the folders in use and what has changed ([CHANGELOG.md](CHANGELOG.md)).

Settings live in the first of these places: the `--config` directory, a `config` directory beside the exe
(portable), `%APPDATA%\AlesteCommander`. On the first start, colors, font, highlighting, keys, toolbar and
favorites are taken over from Double Commander, which is only read. It is found when it is installed, and as a portable copy in
`C:\Double Commander` or one directory deeper, such as `C:\Tools\Double Commander`. Any other place can be entered in the settings.
Without Double Commander, it starts with its own defaults, which have the same keys and colors. Nothing else has to be set up.

`%COMMANDER_PATH%` is the folder of `AlesteCommander.exe`, also for programs and scripts started from it. When buttons
from Double Commander start programs in its folder through this variable, copy these programs to the same place below the new one.

## Use

There is no menu. Everything is a command with a name as in Double Commander (`cm_Copy`, `cm_MultiRename` …), reachable by

- its key (F1 lists them all),
- the toolbar,
- the command palette, Shift+F12,
- typing its name into the command line,
- a script.

| Key | Action | Key | Action |
| --- | --- | --- | --- |
| F3 / F4 | View / edit | Alt+F7 | Find files |
| F5 / F6 | Copy / move | Alt+F5 / Alt+F9 | Pack / extract |
| F7 / F8 | New directory / delete | Ctrl+M | Multi-rename |
| F2 | Rename in place; asks before it overwrites a file | Ctrl+Q | Quick view |
| F9 | Terminal | Ctrl+B | Flat view |
| Letters | Quick search | Ctrl+D | Favorite directories |
| Ctrl+F | Quick filter | Ctrl+O | Output of commands |

All of it can be changed in the settings window (`cm_Options`, the gear on the toolbar).

**Command line.** Up and Down step through the earlier commands, and the arrow at its right end (Alt+F8) lists them. Down behind the last one, Tab and Esc go back to the panel.

**Tabs.** A tab is closed by its ×, by a middle click, a double click or Ctrl+W. A right click also offers to close all others.

**Verify.** With this option in the copy dialog, every copied file is read back from the drive and compared with the original. A copy
that differs is deleted and reported, and a move deletes the original only afterwards. The settings can turn it on for all copies.

**Overwriting.** The copy dialog and the question about an existing file can settle it for all others as well: overwrite all, only older ones, or only those of another size, skip all, or rename.
"Overwrite if the size is different" compares only the sizes, so a file that was changed without getting longer or shorter is skipped. An existing file stays until its new version is complete, so for a moment there has to be room for both. Some old files can only be
written into and are lost when that fails: encrypted ones, those in directories where nothing may be deleted, and from 16 MB on those that are open in a program or have no room beside them.
You are asked about these first, even after "Overwrite all". Smaller ones that are open or have no room are written into without a question. "Overwrite all" is also not meant for files that the same operation has just put there, such as two search results of
the same name: these are asked about once more. Files that a zip archive holds already are asked about in the same way as files in a directory.

**Administrator rights.** When you may not delete or move something, or may not write into a directory such as `C:\` or `C:\Program Files`, you are asked whether to do it as administrator. Then a second process of the program
gets these rights from Windows, does only that step, and ends with the operation. The program itself never has them, so network drives, pausing and verifying work as always. "As administrator" counts for this file or directory and everything below it,
"All as administrator" for the whole operation. It is offered for deleting, moving and copying on this PC. For everything else, `cm_RestartAsAdmin` starts the whole program with these rights.

**Synchronize.** Directories that are links are not entered. What stands in the same place on the other side is marked with "?" and left alone. When a file
has changed since the comparison, you are asked before it is overwritten, and it is not deleted.

**The button `\\`** opens a page with these entries:

| Entry | Shows | Enter |
| --- | --- | --- |
| Linux | the distributions of WSL, when there are any | opens it like a directory |
| Network | computers: at once those that Windows is connected to or that were opened before, and a moment later those that Windows finds | lists the shares of the computer; Windows asks for a name and password when one is needed |
| Recycle Bin | what was deleted, with its old path, its size and the time of the deletion | puts it back after a question; F3 views a file, F8 deletes for good |
| This PC | the drives with their names, phones or cameras that are connected, and paired phones in the Wi-Fi | opens the drive, the phone or the camera |
| Uninstaller | the installed programs, without the apps of the Microsoft Store | starts the program's own uninstaller after a question; F3 shows details |

Other commands for files do not work on these lists and say so. The lists are no directories, so commands typed into the command line do not run there either, except `cd`,
paths and the `cm_…` commands; the same goes for programs on the toolbar whose parameters need a directory.

**Phones and cameras** that are connected by USB are under "This PC". Unlock a phone first, and choose "File transfer" as the use of the cable on it. F5 and F6 copy and move files between the device and a drive,
F3 views a file, F7 creates directories, and Space shows the size of a directory. F8 deletes for good after a question, because these devices have no recycle bin. Files that are opened with Enter are write protected copies.
Alt+F7 finds files there by name, date and size, and "Show in panel" puts them into a tab for F3, F5, F6 and F8.
A moved file is deleted only after its copy has arrived completely. When the connection breaks in the middle, connect the device again and choose "Retry". Names that Windows does not allow, such as `a:b`, are changed in the copy (`a_b`).
Names that are too long for the device, more than about 125 Cyrillic or 255 English letters, are only copied after a question, which offers a shorter name with the same ending. For everything else, copy the files to a drive first; that goes for
editing, renaming, packing, searching for a text, and copying from one place on the device to another. Some cameras allow only reading and deleting.

**Phones in the Wi-Fi** need the app Aleste Link, which is not part of this repository. `cm_PairPhone`, from the palette or the command line, pairs such a phone with this PC: turn the app on, tap "Pair a PC" in it, enter the address that it shows unless it was found already,
and compare the codes on both sides. From then on the phone is under "This PC", with "(Wi-Fi)" behind its name, and everything works there as with a cable. The app has to be turned on for it. "Forget" in the same window removes a phone.

**File operations** show their progress below the panels and on the taskbar button: the upper bar is the current file, the lower one the whole operation. Several stand side by side. Those that wait for their turn share one small field, which can list and cancel each of them. First they count what there is to do, and show how much they have found so far. The taskbar button is yellow when paused, red when a question waits for an answer.
When the connection to a server is lost during a copy, the file is tried again by itself, up to 10 times, before you are asked. An interrupted copy leaves no unfinished file behind: if the server does not answer, it is removed as soon as the server is back, as long as the program is open.

**Change attributes** (`cm_SetFileProperties`, from the palette or the command line, or on a key or button of your choice): read only, hidden, system and
archive, and the times of creation, last change and last access, of the marked files, and on request of everything inside the marked directories.
A box with a dash leaves the attribute as it is.

**Checksums** show later whether files are still unchanged, for example a backup or a download. Both commands have a button on the toolbar, after "Change attributes".

- `cm_CheckSumCalc` calculates them for the marked files, also for all in marked directories, and saves them in one file or in one next to each file: SHA-256, SHA-512,
  SHA-384, SHA-1, MD5 or CRC-32 (`.sfv`). `sha256sum -c` and the like in Linux read these files as well.
- `cm_CheckSumVerify` on such a file, also one from another program, lists what has changed, is missing or could not be read. On another file it uses the checksums next to
  it, or asks for one to compare with, and takes it from the clipboard when there is one. Marked directories are looked through for such files as well. Files without a checksum
  are listed as not checked, and so are links to directories, which are only looked through when they are marked themselves or when a list names files in them. Files on another computer
  than the list, also behind a link, are only read after a question. The same is true for links to files on other computers when checksums are calculated or files are packed.
  Searching for a text, comparing by contents, the quick view, the icons and the comments do not open such links at all.

**Drives.** The buttons above each panel open a drive in the directory that was last used there. A right click on one opens the menu of the Explorer for the drive, for example to eject it. Drives that are not available,
such as a card reader without a card, are faded.

**Drives locked by BitLocker**: when one is opened, Windows asks for the password in its own window, and the panel then goes on to the drive.

**Searching in the viewer** (F3), in text, hex and formatted files, but not in PDF files: F7, Ctrl+F or the magnifier at the bottom right opens the search bar. F3 and
Shift+F3 go to the next place and the one before. In the quick view (Ctrl+Q), the magnifier does the same.

**Markdown files** (`.md`) are shown formatted. 1 shows the plain text and 6 the formatted one again, + and - or Ctrl+wheel change the size. Links to
other files open in the viewer, and Backspace leads back; web addresses open in the browser. Pictures are shown when they are on
this computer; nothing is loaded from the internet. Files over 300 KB are shown as plain text.

**Word documents** (`.docx`, `.docm`, `.dotx`, `.dotm`) are shown formatted in the same way, on white paper: headings, lists, tables, links, footnotes and pictures, but not
the exact layout of the pages, and without headers, footers and comments. Of documents with several hundred pages, only the beginning is shown.
Those with a password have to be opened in Word.

**PDF files** are shown page by page in the viewer and in the quick view. Left and Right go to the previous and the next page, Ctrl+G to any page. F changes
between the whole page and the whole width, * shows the real size, + and - or Ctrl+wheel change it. Windows draws the pages as pictures, so their
text can be neither searched nor copied. Those with a password have to be opened in another program.

**Images in the viewer** (F3): Left and Right go to the previous and the next image, and keep going while the key is held down. Home and End go to the
first and the last one. Del deletes the image that is shown, in the same way as in the panels (Shift+Del the other way), and goes on to the next one.
Images in archives cannot be deleted there.

**Keys of the viewer**: F1 lists those that work with what is shown. Typing filters the list, and Enter runs the chosen one.

**Mark by mask** (Num+, and Num- to unmark) also lists the search templates, which are saved in the search window (Alt+F7): a double click takes one,
or choose it and press Enter.

**Compare** (`cm_CompareContents`) shows two marked files, or the files at the cursors of both panels, side by side. The file
at the cursor is also compared with one of the same name in the other panel. Alt+Up/Down steps
through the differences, Alt+Left/Right copies one to the other file, Ctrl+Z undoes, Ctrl+S saves, F7 finds and marks the text (F3 goes on,
Esc stops a long search). Files that are no text are shown as bytes, and can only be looked at. An external program can be set in the settings instead.

**Camera raw files** (CR2, CR3, NEF, ARW, DNG, RAF, ORF, RW2 …) show the picture that the camera has stored in them. If it is smaller
than the image of the sensor, zooming to 100 % or more loads all details; this needs Microsoft's free Raw Image Extension.

## Built-in helpers

These commands began as small programs of my own. They can be run from the command palette (Shift+F12), or get a key or a button in the settings.

| Helper | Command | What it does |
| --- | --- | --- |
| CompareNames | `cm_CompareNames` | Marks the files of the other panel that have a counterpart among the marked ones, by similar name, same name (also without the extension), size or content |
| UnzipFromList | `cm_UnzipEach` | Extracts each marked zip file into its own directory, overwrites what is there, and then **deletes the zip file for good**. It stays when anything in it was damaged or skipped. |
| Nasr, directory | `cm_RenameSets` | Below the directory at the cursor: `07 Title [Site] Mar 5, 2021` becomes `Title 2021-03-05 [Site]`, images move out of a lone `images` directory and get numbers of the same length |
| Nasr, files | `cm_PadNumbers` | Gives the numbers of the marked JPEG images the same length, also in names like `set (9).jpg` |
| V4k | `cm_DownloadedSet` | Makes a directory name of the text that was copied from the web page of a download, and moves the marked files (MP4, ZIP) there. The directories above are remembered. |

## Scripts

PowerShell files in the `scripts` directory of the configuration. Each one is a command that can be bound to a key or
put on the toolbar. The first lines may hold `# name:`, `# description:` and `# icon:`.

```powershell
# name: Select big files
$panel = Get-AcPanel
Select-AcItem ($panel.Items | Where-Object Size -gt 100MB | ForEach-Object Name)
```

Available: `Get-AcPanel`, `Set-AcPath`, `Select-AcItem`, `Invoke-Ac cm_…`, `Show-AcMessage`, `Confirm-Ac`, `Read-AcInput`.
A script runs in its own process with the rights of the program. Output appears below the panels.

## Structure

- `src/AlesteCommander.Core`: listing, operations, archives, search, rename, synchronize, settings, script host. No UI.
- `src/AlesteCommander`: the WPF program. `Commands` maps keys to commands, `MainWindow.Commands.cs` holds all of them,
  `Controls/FileListView.cs` draws the file list. Settings, search, multi-rename, synchronize and compare follow MVVM:
  `ViewModels` holds their logic, which knows no window, and `Dialogs` the windows with layout, bindings and keys.
- `tests/AlesteCommander.Tests`: tests of both, including the real main window outside of the visible desktop.
  Set `ALESTE_SHOTS` to a directory to get pictures of the windows.

## Not included

Extracting RAR and 7z archives that have a password (ZIP works). Brief and thumbnail views, FTP and other network protocols, typing in the
compare window, Double Commander plugins, Lua scripts.

## License

[MIT](LICENSE)
