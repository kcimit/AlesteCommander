# Changes in Aleste Commander

## 0.10.1 (2026-12-23)

- Copying and moving always start from the panel that was used last. Before, they could go in the wrong direction: Tab led to the other panel and back again when it was held down a little too long,
  and a click on the column titles, the scroll bar, the directory tree, the free space, the search field or the status line did not make that panel the active one. Turning the mouse wheel still does not.
- In the panel that is not active, the current file has only a thin frame instead of a filled bar. Its color can be changed in the settings.
- The program has a new icon that is easier to find on the taskbar, and extracting each zip file into its own directory has a new one, too.
- The directories for downloaded sets are listed in the settings as "Video and images" and "Video or images".

## 0.10.0 (2026-12-22)

- Command line: Up and Down step through the earlier commands, and an arrow at its right end lists them, as Alt+F8 and Ctrl+Down do. Tab, Esc on an empty line, or Down behind the newest command go back to the panel.
- Every tab has a × that closes it, except the only one. A right click on a tab also offers to close all others.
- Names that begin with signs are sorted as in Windows and Double Commander. `#recycle` now stands before directories that begin with `_`, and names with hyphens can move a little.
- The protection of files that are moved onto themselves was tried with a Linux distribution, by its two names `\\wsl$` and `\\wsl.localhost`: it works.

## 0.9.3 (2026-12-22)

Six corrections for overwriting files.

- You are asked, even after "Overwrite all", before a new version is written directly into the old file, because the old version is lost when that fails or is cancelled. This concerns encrypted files,
  directories where nothing may be deleted, and files of 16 MB and more that are open in a program or have no room for both versions.
- A file that is compressed by itself is replaced like any other and stays compressed. In 0.9.2 it was lost when the copy was cancelled or failed.
- When a finished new version cannot be written completely into an old file that is open in a program, it is kept in a file ending in `.~tmp` beside it, and the message names it. Before, it was deleted.
- Files that are moved onto themselves by another path are recognized before anything is touched, by a temporary file instead of their paths. That should also work for a drive that is reached
  through a Linux distribution, which was not tried.
- Copying a symbolic link over an existing file no longer connects to the computer that the link leads to, and a link can replace another one that leads to the same file.
- Files of 16 MB and more that are open in a viewer are no longer copied twice.

## 0.9.2 (2026-12-22)

Corrections for overwriting files, most of them for what 0.9.1 had changed.

Copying and moving:

- Files that are moved onto themselves by another path, such as a second drive letter for the same server, are no longer deleted. You get a message and they stay.
- Copying a directory into itself by such a path is refused. Before, it did not end.
- An overwritten file keeps its date of creation and its compression, and an encrypted file is written into directly, so that it stays encrypted.
- Where you may change files but not delete them, no files ending in `.~tmp` are left behind.
- When another program has the old file open, files of 16 MB and more are no longer copied twice. If it is opened during the copy, the finished new version is kept until it is in the old file.
- Rights that a drive does not take over no longer end the whole operation.

Zip files:

- "Overwrite older" leaves files alone that have not changed. Zip files store times only to two seconds, so nearly every file counted as newer than its own copy in there.

## 0.9.1 (2026-12-22)

Ten cases in which files or changes could get lost are corrected.

Copying and moving:

- When an existing file is overwritten, it stays until the new version is complete. Before, it was gone when the copy failed halfway. For a moment this needs room for
  both files, and a file ending in `.~tmp` stands beside the old one; without that room, the new version is written into the old file as before.
- Several files of the same name, such as search results from different directories, no longer replace each other with "Overwrite all". You are asked once more.
- When another program writes to a file while it is moved to another drive, the original stays and you get a message. "Retry" copies it again.
- Copying into a zip file follows the choice in the dialog, such as "Skip all", and otherwise asks about files that are already in it. Before, they were always replaced.
- A program that you drag files from is always told that they were copied, so that it does not delete them itself.

Synchronize:

- Files behind a directory that is a link are marked with "?" and left alone. Before, they counted as missing, and an old copy could replace the newer file or be deleted.
- A file that has changed since "Compare" is not overwritten without a question, and not deleted.

Closing and saving:

- When Windows shuts down while a text is not saved or files are still being copied, Aleste Commander asks first. Before, the changes were lost.
- When another program has saved a new file beside one that you had opened from an archive, you are asked before it is deleted on exit.
- A changed zip file and the settings are written to the drive before they replace the old file, so that a power cut does not leave them empty.

## 0.9.0 (2026-12-22)

New:

- Image viewer: Home goes to the first image and End to the last one.

Corrected in multi-rename:

- "Already exists" goes away when you have deleted or renamed the file in the way and come back to the window. Before, the window had to be closed and opened again.
- "Undo" also works on a share whose top directory you may not open. Since 0.8.8 it said there that the files were not found.

Corrected for commands in network directories, which need a drive letter:

- Letters that belong to drives that are not there at the moment, such as an encrypted volume that is not mounted yet, are only taken when no other is free.
- A letter that was left over after a crash, or that a second Aleste Commander uses, is no longer shown as a drive, and is used again.

## 0.8.8 (2026-12-22)

Corrected in the file list and in the windows:

- The file list stays where you have scrolled to when something changes in the directory. Before, it jumped back to the cursor each time.
- Esc closes an open list, calendar or palette first, and only the next Esc the window.
- A double click on the scroll bar or the column titles of the search results no longer closes the search.
- The compare window and the viewer scroll with a touchpad and with fine mouse wheels.
- In the keyboard settings, Tab goes on to the next field and no longer replaces the shortcut.
- An import from Double Commander that fails changes nothing.
- When two windows are open, choosing or deleting a preset or a search template always takes the one that is shown.

Corrected in multi-rename:

- Typing no longer waits for the network. Names that exist already are read once in the background, and again right before renaming.
- What could not be undone is listed, and "Undo" can be pressed again for it. Before, the old names were lost.
- Files whose names differ only in upper and lower case, as in Linux, can be renamed together and undone.

Corrected in other places:

- Synchronize: when an option such as "Mirror" is changed, the list is cleared and the directories have to be compared again. Before, "Synchronize" still did what the old options said.
- Compare: the text that was found is marked. The search in large files is faster, does not block the program, and Esc stops it. Scrolling right after a difference was copied no longer causes an error.
- A document that is opened from the command line in a network directory keeps its path until Aleste Commander is closed. Before, it lost it after half a second.

## 0.8.7 (2026-12-22)

Corrected about links to other computers:

- Packing no longer leaves out files without a word. When a link leads on to one more computer, that one is asked about as well, and files that are not in the archive are named at the end.
- Such a link to a program or an icon has the usual icon of its type now. For its own icon, Windows would have signed in on the other computer as soon as the directory was opened.
- The quick view shows where such a link leads and does not open it. Comments are not read or saved through one.

## 0.8.6 (2026-12-22)

Corrected:

- In rare cases the program stayed in memory without a window after it was closed, and locked its files. Now it ends itself after 5 seconds then, and writes that into `errors.log` beside the settings.

## 0.8.5 (2026-12-22)

Corrected with checksums:

- A computer that does not answer is waited for only once, and not again with each link to it. It is asked again when you choose "Retry". Marked lists are read with progress and "Cancel".
- When a list names files behind a link to a directory, the link is looked through as well, so new files there are shown as "no checksum".
- Checking many marked directories at once no longer hangs at the end of the search.
- Files behind links are read when they lie below directories that you have no rights for, and when the way to the opened directory leads over two computers.
- After a very short interruption, a marked link or a list that is a link is tried once more.

Corrected about links to other computers, where Windows would sign in by itself:

- Packing asks before it reads such links. Searching for a text and comparing by contents do not open them.
- Saving checksums, changing zip files and extracting do not write through a link that has the name of their temporary file.
- Such a link is also recognized when its name differs from that of a directory beside it only in upper and lower case.

## 0.8.4 (2026-12-22)

Corrected, all about checksums:

- Calculating them asks before it reads links to files on other computers, as checking does. Before, it connected without a question.
- A link is only opened when it is known where it leads. Some unusual ones to other computers were not recognized. Those that cannot be followed are "Not readable", with the reason.
- After a very short interruption, a file is tried once more. Files that were not found at first are looked for again when it is their turn.
- Files below directories that you have no rights for are checked. Before, they were "Not readable".
- Files on a share are checked even when only a directory further down can be opened, as on some WebDAV servers.
- Links to directories do not count as "Not checked" when a list names the files in them, because these are checked.

## 0.8.3 (2026-12-22)

Corrected, all about checking checksums:

- Links to directories inside a marked directory are listed as "a link, not looked through". Before, nothing told that they were left out. A link that is marked itself is looked through.
- Links to other computers are not opened without a question, because Windows signs in there by itself. Those that are found in a marked directory are only listed.
- In the question before connecting to another computer, "Cancel" is the standard button. It can come while you are typing something else, and Enter connected.
- When a drive or a share goes away for a moment, the check waits up to a minute for it and goes on. Before, all its other files were "Not readable".
- While checksums are looked for in marked directories, a computer that does not answer is no longer waited for with each list.
- Deleted files behind a link are "Missing" again. They are "Not readable" only when the drive or share that the link leads to is not there.
- A list that names a directory above the marked one, such as "..", no longer stops the whole check.
- The limit of 3 million files counts for all lists together that are checked at once.

## 0.8.2 (2026-12-22)

Corrected:

- Checking checksums:
  - Marked directories are looked through for checksums, also for those in one file next to each. Before, they were listed as "Not checked" although their files had some.
    Files in them without a checksum are listed one by one.
  - A drive or computer that does not answer is asked once and not for every file, which could take hours.
  - Files behind a link to a drive that is not connected are "Not readable" and no longer "Missing".
  - A list may name up to 3 million files. A made-up one with many more could take all memory.
- In questions, the key C always means "Cancel". Before, it meant "Connect" in the question whether to connect to another computer, and also "Continue" and "Change" in others.

## 0.8.1 (2026-12-22)

Corrected, all about checksums unless something else is named:

- Checking:
  - Marked files and directories without a checksum are listed as "Not checked". Before, the result said that all files are unchanged and did not mention them.
  - Files that cannot be reached, for example without permission or on a drive that is not there, are "Not readable" and no longer "Missing".
  - In `.sfv` lists, files whose names begin with `#` or `;` are no longer left out.
  - When a whole list was copied, the checksum in the line of the file is used, not the first one. When none belongs to the file, none is suggested.
  - Lists larger than 64 MB can be read, up to 512 MB.
- Calculating:
  - A place that cannot be written to shows at once, and not after all files were read.
  - The suggested name is right at the top of a network share, also for "Pack files". In the list of shares of a computer it leads to the other panel or to your own directory.
  - A list whose name has none of the usual endings gets one, because it could not be recognized later.
  - A file whose name contains half of an emoji is asked about, and no longer stops all others.
  - The cursor goes to the new list only when you have not moved it in the meantime.
- In directories whose names end in a dot or a space, new lists of checksums and new archives come into that directory and not into another one.
- Lists of checksums, and texts in the viewer, can no longer lead to another computer without a question by writing its name in an unusual way. The question
  whether to connect names up to 200 places and tells how many more there are.

## 0.8.0 (2026-12-22)

New:

- Checksums show later whether files are still unchanged, for example a backup or a download. Two buttons after "Change attributes", between separators,
  are for them; a toolbar that you have already gets them once, and when you remove them they stay away.
  - "Calculate checksums and save them" (`cm_CheckSumCalc`): for the marked files and all in marked directories, in one file or in one next to each file.
    SHA-256, SHA-512, SHA-384, SHA-1, MD5 or CRC-32 (`.sfv`), in the form that `sha256sum` and the like read as well.
  - "Check files against their checksums" (`cm_CheckSumVerify`): on such a file, also one from another program, it lists what has changed, is missing or could
    not be read. On another file it uses the checksums next to it, or asks for one to compare with, and takes it from the clipboard when there is one.
  - Files on another computer that such a list names are only read after a question.

## 0.7.1 (2026-12-22)

Corrected:

- After F7 the cursor always goes to the new directory. Sometimes it stayed where it was, because another refresh of the panel came in between. The same is
  true after renaming a file, also with F6 to a new name in the same directory.

## 0.7.0 (2026-12-22)

New:

- The button `\\` opens a page with more entries, as in Double Commander:
  - Linux: the distributions of WSL, when there are any.
  - Network: the computers, as before.
  - Recycle Bin: what was deleted, with its old path, size and time. Enter puts it back, F3 views a file, F8 deletes for good. The questions show the time
    and the size, because the same file can be there several times. Files go back to the drive whose bin they are in, also when its letter has changed.
  - This PC: the drives with their names, and phones or cameras that are connected.
  - Uninstaller: the installed programs. Enter starts the program's own uninstaller after a question, F3 shows details.
- These lists are no directories: commands typed there are refused, except `cd`, paths and the `cm_…` commands, and so are programs on the toolbar whose
  parameters need a directory.
- The title of the window, and so the taskbar, shows only the location. The version stands in the title of the settings window.

Corrected:

- Archives such as `.rar` and `.7z` have the icon of their program also when Windows has no default program for them.
- Extracting with "Overwrite existing files", and "Unzip each", ask before they replace a file of yours that only happens to have a name such as
  `readme (2).txt`, which an archive with both `README.txt` and `readme.txt` needs for the second one. When you skip it, the zip file is kept.
- The title and the prompt of the command line follow when you change the tab.
- Long paths in lists keep the name at their end and lose directories instead.
- Drive icons are no longer missing when several drives ask for them at the same time.

## 0.6.2 (2026-12-22)

Corrected:

- A click on a file that is not marked removes all marks in the panel, as in Double Commander. On a marked file they stay, so that all of them can be
  dragged, and Ctrl and Shift add to them as before.
- Dragging a file that is not marked takes that file, and no longer the marked ones.

## 0.6.1 (2026-12-22)

Corrected:

- Extracting an archive again replaces the files of the first time, also when it holds names that are one and the same on Windows, such as
  `README.txt` and `readme.txt`. Before, the second of them was added as another copy each time, such as `readme (3).txt`.

## 0.6.0 (2026-12-22)

New:

- Del in the image viewer deletes the image that is shown and goes on to the next one. It asks and uses the Recycle Bin as in the panels, and
  Shift+Del does it the other way. This works when the viewer was opened from a panel, and not for images in archives.
- "Mark by mask" and "Unmark by mask" (Num+ and Num-) list the search templates below the mask, as in Double Commander.
- F1 in the viewer lists the keys that work with what is shown. Typing filters the list, and Enter runs the chosen one.

Corrected in archives:

- "Unzip each" no longer loses files whose names are one and the same on Windows, such as `README.txt` and `readme.txt`: the second one gets another name.
- Files in an archive whose names differ only in upper and lower case are shown as two files, and deleting one leaves the other.
- A damaged file no longer ends the extraction: the program asks, and Skip goes on with the next file. In a zip, all other files are extracted.
- Deleting or replacing a file in a large zip no longer loads the archive into memory.
- Progress, Pause and Cancel work from the beginning when a large zip is changed.

Other corrections:

- A file named `nul`, as Git Bash leaves behind, can be copied, moved and deleted, and so can the folder around it.
- In the flat view, search templates and highlight colors look at the name of a file and no longer at its path.
- A search that follows links finds files again that it reaches only through a link, because of the limit of the depth or an excluded directory.
- Write protected links can be deleted for good, and moved to another drive.
- Files with a time after the year 9999 can be compared and edited.
- In Markdown files, a heading, list, table or code block directly below a link definition is shown as such.
- Comments that contain a path such as `D:\new` are no longer shown with a line break in it. Line breaks are now marked as by Total Commander.
  Comments of several lines from earlier versions show `\n` until they are saved again.

## 0.5.1 (2026-12-22)

Corrected:

- Del: when one of the marked items cannot go to the Recycle Bin, such as a file in use, the question is about that one alone, and Skip leaves only
  that one behind. Before, up to 39 other items could stay where they were without a word.
- Copying a folder that contains a junction, or moving it to another drive, no longer needs Developer Mode or administrator rights: the junction is
  copied as a junction, with the same target. Before, it became a symbolic link, which failed without those rights.
- A search that follows links no longer goes around in circles when a link leads back to a directory above it, and no longer lists files twice
  because a link leads into a directory that the search covers anyway.
- Files with a time after the year 9999, which Windows allows, show 31.12.9999 and can be copied, packed and searched. Before, the panel showed an
  error each time it drew them, and "Change attributes" could not be opened on them.

Also:

- New settings have "Change attributes" on the toolbar, after Multi-rename.

## 0.5.0 (2026-12-21)

- "Change attributes" (`cm_SetFileProperties`), as in Double Commander: read only, hidden, system and archive, and the times of creation, last change
  and last access, of the marked files and directories, and on request of everything inside them, but not behind links. Where the files differ,
  the box shows a dash and leaves each as it is. It is in the command palette (Shift+F12) and can be put on a key or a toolbar button.

## 0.4.2 (2026-12-21)

Corrected in the viewer:

- Word documents whose main part has another name, as Office 365 sometimes writes them, are shown instead of refused. Their styles, numbers and
  notes are found by their kind, not by their usual names.
- Numbers with a zero in front ("01.") go on as "10." instead of becoming dots, and lists that begin at 0 begin at 0.
- A picture in a table makes its column wide enough where there is room, and no longer reaches into the next column where there is not.
- Tall pictures are as sharp as wide ones.
- Old WMF drawings without a size keep their own shape instead of that of the screen.
- A PDF file with a page that Windows cannot read says so instead of showing nothing.
- A made-up Word document can no longer make the viewer stand still or take a lot of memory: the limit of a long document now also holds within
  one paragraph, in tables without text and for notes, and pictures that would unpack to more than 64 million pixels are left out.

Also:

- The icon of "Compare by similar names" comes with the program, as those of the other helpers do. The folder `plugins` beside the program is
  no longer needed.

## 0.4.1 (2026-12-21)

- Word documents are shown in black on white paper, as in Word. Markdown files stay dark.

## 0.4.0 (2026-12-21)

New in the viewer (F3) and the quick view (Ctrl+Q):

- Word documents (`.docx`, `.docm`, `.dotx`, `.dotm`) are shown formatted, with headings, lists, tables, links, footnotes and pictures, and can be
  searched. The pages do not look exactly as in Word.
- PDF files are shown page by page. Left and Right go to the previous and the next page, Ctrl+G to any page, F changes between the whole page and the
  whole width, and + and - or Ctrl+wheel change the size. Windows draws them as pictures, so their text cannot be searched or copied.

## 0.3.1 (2026-12-21)

Corrected, where files or work could be lost:

- Opening the history of a field in "Find files" a second time could end the program, together with everything it was copying. An error that
  cannot be shown in a window of the program now comes as a message of Windows, and the program goes on.
- The editor asks before it saves a file with bytes that are no text in its encoding. Before, they were replaced without a word.
- "Replace all" in the editor no longer replaces text with invisible characters in it, such as soft hyphens.

Also corrected:

- Files of any size can be added to an existing zip file, and large ones no longer need twice their size in memory.
- When a file has the name of a directory in the archive, extracting asks and goes on with the rest.
- Files that are renamed in search results stay in the list, also by multi-rename or when a directory around them is renamed. In the flat
  view, the cursor stays on them.
- "Show in panel" leads back to the directory that was searched, also when it was typed as `.` or has a semicolon in its name.
- Multi-rename says when a pattern takes too long, instead of showing the names from before.
- Searching in the viewer: it ends when another file is opened, and begins in formatted texts where you are reading. More letters in the field
  no longer skip the place that was just found, and the right place is marked behind characters that are no UTF-8.
- Links in Markdown files whose targets stand in a quote or a list work, and a double click on a link needs only one Backspace.

## 0.3.0 (2026-12-21)

New:

- The viewer and the quick view show Markdown files (`.md`) formatted, with tables, lists, pictures and links. The key 1 shows the
  plain text, 6 the formatted one. Links to other files open in the viewer, Backspace leads back. Pictures from the internet are not loaded.
- The viewer has a search bar: F7, Ctrl+F or the magnifier at the bottom right, there also in the quick view. F3 goes to the next place, Shift+F3
  to the one before, and at the end it goes on from the other side.

Corrected, where files or work could be lost:

- Packing files of the same name from different directories: each one gets its own name in the archive. Before, only one was kept.
- A file that cannot be read while packing keeps its old version in the zip file.
- "Reset everything" in the settings keeps the presets for renaming and the search templates.
- The editor keeps the line ends of files that have several kinds of them.
- Pasting cut files no longer clears what was copied in the meantime, and after a cancelled move they can be pasted again.

Also corrected:

- Write protected zip files are changed after a question, and no `.~tmp` file stays behind.
- Extracting with a password does not ask again whether to overwrite.
- A file that cannot be opened gives a message, also after Enter, a double click, a drop or a toolbar button.
- Searching works in directories with a semicolon in the name and with variables such as `%TEMP%`, and says when a directory cannot be read.
- Comparing directories by contents goes on after a file that cannot be read, and marks it with `?`.
- An external viewer also gets files from archives.
- A cancelled flat view stays cancelled, and directories sorted by their calculated size stay in order.
- `cm_OperationsViewer` pauses all operations, or lets all go on. It no longer swaps running and paused ones.
- Looking at the page "Keyboard" of the settings no longer changes which command wins when a key is used twice.
- Packing the directory `Project 1.5` suggests `Project 1.5.zip`, and start directories may end in a dot.
- The question about overwriting says "same date" instead of calling the existing file newer.
- The quick view no longer goes on measuring directories that the cursor has left.

## 0.2.0 (2026-12-21)

New:

- Verify, in the copy dialog and the settings: copies are read back and compared before a move deletes the original.
- V4k is built in (`cm_DownloadedSet`).
- The toolbar button "Helpers" lists CompareNames, both functions of Nasr, and V4k. Lists of such buttons show icons.
- Opening a drive that BitLocker has locked brings up the unlock window of Windows, and then goes on to the drive.
- The taskbar button shows the progress of file operations: yellow when paused, red when a question waits.
- The version is shown in the title of the window. `cm_About` tells more.
- Settings are also taken over from a portable copy of Double Commander.

Changed:

- Image viewer: holding Left or Right goes on image by image and skips none.
- The marks go off when copying or moving starts, as in Double Commander.
- The size column shows `<CALC>` and `<WAIT>` while sizes of directories are calculated.
- CompareNames follows the rules of its latest version, and Nasr also adds zeros in names like `set (9).jpg`.
- The small buttons `*` `\` `..` `~` `<` above the panels are gone. Ctrl+D, `Ctrl+\`, Backspace and Ctrl+Shift+Home do the same.
- TeraCopy, SetExifDate, JPEGView, and the folders of Nasr and UnzipFromList are not needed any more.

## 0.1.0

The first version.
