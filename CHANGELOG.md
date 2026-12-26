# Changes in Aleste Commander

## 0.21.1 (2026-12-26)

- Operations that wait for their turn, for example when many zip files are unpacked, share one small field instead of an empty one with bars for each. It says how many are waiting and what comes next.
  The arrow lists them, each with its own button to cancel it. What is cancelled there disappears at once.
- Multi-rename, when a new name still belongs to another file of the list:
  - When a file in a chain such as 1 → 2, 2 → 3, 3 → 4 cannot be renamed, those that wait for its name keep theirs, and the message says so. Before, one of them could be left with a temporary name such as `2.~ef958f6c…`.
  - Files that change places all get their new names or all keep the old ones. This also works with very long names now.
  - A directory and files in it can be renamed together, in whatever order they are listed.

## 0.21.0 (2026-12-25)

- "Find files" (Alt+F7) also searches phones and cameras, with a cable and in the Wi-Fi. It begins in the directory that the panel shows, or in the marked ones. Before, it began in your directory on C:.
  - Names, dates, sizes, the depth and excluded directories work as on a drive. The contents of files cannot be searched there: copy them to a drive for that.
  - F3 shows a file that was found, and "Show in panel" puts all of them into a tab, from which they can be copied, moved and deleted.
  - When the phone is lost in the middle, the search tries once more, and otherwise says that there can be more files than it shows.
- When a directory on a phone is moved together with files in it that are marked as well, there are no more errors about these files.

## 0.20.0 (2026-12-25)

- When a file gets a name with F2 that another file has already, the program asks whether to overwrite that one, and shows size and date of both. "Use this name" takes another name instead. Before, there was only a message, and the new name was lost.
  For directories it stays a message.
- The question about an existing file is not answered any more by an Enter key that is still held down from before.

## 0.19.1 (2026-12-24)

- A phone in the Wi-Fi that sleeps deeply gets more time to wake up, 20 seconds instead of 12, and is asked more often meanwhile.
- When a phone in the Wi-Fi answers but the connection breaks at once, it is tried again by itself. When it does not work after all, the message also tells the reason.

## 0.19.0 (2026-12-24)

- A phone can be used in the Wi-Fi, without a cable, when it has the app Aleste Link. `cm_PairPhone` (Shift+F12, "Pair a phone in the Wi-Fi") pairs it with this PC: tap "Pair a PC" in the app, and compare the code that both show.
  After that the phone is under "This PC" with "(Wi-Fi)" behind its name, and F3, F5, F6, F7, F8 and Space work there as with a cable.
  - The connection is encrypted, and both sides know each other from the pairing. The internet is not needed.
  - The phone can be browsed while files are copied to it, and several copies can run at the same time.
  - When the Wi-Fi is lost for a moment, the copy is tried again by itself, up to 10 times, before you are asked. When the phone has got another address, it is looked for in the network.
  - Every PC has to be paired for itself: the key of a PC stays in Windows and does not go along with the portable copy.
- The list of all commands (Shift+F12) also finds a command by its name, such as `cm_PairPhone`.

## 0.18.0 (2026-12-24)

- "Compare names" has a new choice "Exact except extension": it finds the files with the same name whatever their extension is, for example `IMG_1.cr3` for `IMG_1.jpg`. Only what stands behind the last dot is left out.
- The question that comes when the program is closed while files are still copied, moved or changed has clearer buttons: "Stop and exit" and "Keep running". Enter now keeps them running; before, it stopped them.

## 0.17.0 (2026-12-24)

- The progress of file operations has two bars, as in Double Commander: the upper one is the current file, the lower one the whole operation, each with its percentage. Operations without data, such as deleting, have only the lower one.
- It no longer takes the whole width of the window. Operations that run at the same time stand side by side, and below each other only when there is no more room.
- It shows the name of the current file; the hint has the whole path. Below that are the files and data done so far, the speed, and the time that is left.

## 0.16.2 (2026-12-24)

- Names that are too long for a phone or camera are not sent to it any more. A phone does not refuse such a name: it gave no answer for half a minute, and then the program asked to unlock it or to connect it again.
  Now the question comes at once and tells the reason: 255 bytes are possible, and a Cyrillic letter takes two of them, so that is about 125 letters. "Shorten" copies the file with a shorter name and the same ending, such as `.mp3`,
  and "Shorten all" does so for all others as well. When a file with the shorter name exists already, there is a question even after "Overwrite all", because it can be the copy of another file. New directories (F7) on a phone get the same message.
- On drives, the message says as well when a name is too long, instead of "The filename, directory name, or volume label syntax is incorrect": when copying, moving, renaming and creating directories.
  Many servers have the same limit as phones; when that can be the reason for an error, the message mentions it.

## 0.16.1 (2026-12-24)

- A panel that shows a directory on a phone shows new files while others are still copied to it. A phone answers nothing else while it receives a file, so most of these refreshes failed with "The device is busy with something else".
  Now they wait until the current file has arrived, and the next file waits for them.
- The same is true for everything else that is done on the phone meanwhile: opening a directory, F7, or a second copy. When a large file is on its way, that can take a moment; the status line says so, and Esc cancels.

## 0.16.0 (2026-12-24)

- Drives that are not available are faded: the slots of a card reader without a card, and network drives whose computer does not answer. That is so on the drive buttons, in the list of drives (Alt+F1, Alt+F2)
  and, for the drives of this PC, on the page "This PC". They become normal when a card is inserted. Where Windows does not tell that, it is noticed when the drive is opened, or with Ctrl+R.
  The list of drives left such drives out before.
- A right click on a drive button opens the menu of the Explorer for the drive, with "Eject", "Format", "Properties" and what other programs have added. "Open" in it opens the drive in the panel.
  The page "This PC" has the same menu.
- The hint of a drive button says when the drive is locked by BitLocker.

## 0.15.0 (2026-12-23)

- Existing files can be overwritten only when their size is different. "Overwrite if the size is different" is in the copy dialog and in the question about an existing file, for drives, phones and archives.
  Files of the same size are skipped, whatever their dates are. That helps when another program has left incomplete copies, or when the dates got lost.
- Copying from network drives begins sooner. Before anything is copied, everything is counted, and now eight directories at once are read for that, which was about three times as fast on a drive in a wireless network.
  The same is true for packing, checksums, deleting and the sizes of directories.
- When the connection to a server is lost while files are copied, the program tries again by itself, up to 10 times for each file and for a little more than a minute, and only then asks. The progress line shows
  `connection lost, retry 3 of 10`. The file begins anew, and an old file at the target stays until the new one is complete. Other errors, such as missing rights, are asked about at once as before.
  - Before the next try, the incomplete copy is removed that the lost connection has left behind. Before, "Retry" could only fail then, because the file existed already.
- No unfinished file stays at the target when copying or moving was interrupted, also from phones and archives. When the server does not answer any more, the file is named, and removed as soon as the server is back, as long as
  the program is open. A file that you have put there yourself meanwhile stays. Files that were complete already stay as well.
- While an operation still counts, it says so and shows how many files and how much data were found so far, instead of `0/0   0 %`.
- Phones and cameras:
  - A panel that shows the directory on the device shows new files every few seconds while others are still copied, not only at the end.
  - When the connection breaks in the middle of a copy, connect the device again and choose "Retry": the copy goes on. Before, every further try failed.
  - Copying, moving or deleting many marked files begins sooner, because their directory is read only once. A device that does not answer no longer holds up the others.
  - A path never leads to another device of the same kind, also when Windows shows the same name for both. Phones with USB debugging are found again after another use of the cable is chosen.
  - A camera whose two cards have the same name can be used: they get numbers. Of two files that look the same in the panel, the wrong one is no longer deleted; the program refuses instead.
  - A copy that is incomplete or damaged and could not be deleted from the device is named at the end, also after "Cancel". "Retry" after a replacement that has failed halfway only does what is left.
  - "Overwrite older" asks when the device does not tell the date of a file. A file on the PC that is replaced from a device keeps its rights, its compression and its date of creation, and an encrypted one is only replaced after a question.
  - A file with an impossible date no longer ends the whole copy, a file on the PC can be overwritten by typing its path, and a mark does not spread to a file whose name differs only in upper and lower case.
  - No error windows by themselves when a phone is switched to charging: the panel goes back to "This PC". A slow drive no longer makes a phone look disconnected.
  - Cancelling ends after a few seconds, also when the device hangs, and a directory can be opened while a large file is copied to the device.
- A panel whose network share does not answer for a moment stays in its directory instead of going to "Network".

## 0.14.0 (2026-12-23)

- Phones and cameras open in the panel instead of the Explorer: `\\`, "This PC", and Enter on the device. F5 and F6 copy and move files in both directions, with progress, cancel, verifying and the usual questions about
  existing files. F3 views a file, F7 creates directories, F8 deletes after a question, for good, because these devices have no recycle bin. A phone has to be unlocked and set to "File transfer".
  - A moved file is deleted only after its copy has arrived completely, and only when it was not changed meanwhile. An old file on the device is replaced only by a complete new one.
  - Everything else, such as editing, packing or renaming, has to be done with a copy on a drive, and says so.
- "This PC" shows by itself when a phone, a camera or a drive was connected or removed. A phone is found again when you choose another use of the USB cable on it, which gives it another address in Windows.
- The sizes of directories inside archives are calculated as well, with Space, F3, the button for the sizes of all directories, the occupied space and the quick view. They are the sizes of the files when unpacked. Nothing is unpacked for that.

## 0.13.2 (2026-12-23)

- Calculating the sizes of directories (Space, F3, Ctrl+L and the like) ends when you go to another directory in that tab or close the tab. Before, it went on unseen and kept the drive busy. A refresh does not end it, nor does another tab in front.
- The taskbar button shows the same progress as the window. Before, an operation that had ended meanwhile, such as deleting a file, made a long copy look nearly done. When several run at once,
  it shows how much of all their data is done.

## 0.13.1 (2026-12-23)

- Changing only upper and lower case in the name of a directory in a protected place could delete it when it was empty, and empty directories in it. Now it is renamed.
- Deleting or moving a protected directory asks about administrator rights once, and before anything is copied, instead of once for each file.
- Files in protected directories: "Retry" works after the program that had the old file open was closed, write protected files can replace others, and one file can replace another in the same directory.
- No administrator is needed any more for overwriting a file that you may change yourself, even when its directory is protected, or for copying links to directories into `C:\`.
- The process with administrator rights could be led to other files by a program that exchanged directories for links at the right moment. Now it holds on to what it has checked.
- Toolbar: a button for another program is no longer taken for one of the built-in helpers because its name ends in the same way.
- Portable copy: helpers that ask for administrator rights and those with 32 bits start again. Renewing the copy while a helper is open leaves its .NET complete and says what to close.

## 0.13.0 (2026-12-23)

- When something cannot be deleted, moved or copied only because administrator rights are missing, for example in `C:\` or `C:\Program Files`, the program asks whether to do it as administrator. Only that step gets these rights,
  the program itself does not. "Skip" stays the answer of Enter.
- "As administrator" counts for this file or directory and everything below it, "All as administrator" for the whole operation. A file that is replaced keeps its rights and its date of creation.
- Not included: new directories (F7), renaming, the editor, archives, and network drives.

## 0.12.1 (2026-12-23)

- When another order was chosen while a drive or directory was still loading, the arrow moved to the new column, but the files came in the old order. Now they always have the order that the arrow shows.

## 0.12.0 (2026-12-23)

- The folder of the program can be carried to other computers: it holds the settings in `config` and .NET in `dotnet`, so nothing has to be installed there. Programs in `Programs` that need .NET
  use the same one.
- `Publish-Portable.ps1` makes such a folder, and brings the versions of .NET that the programs in it need.

## 0.11.0 (2026-12-23)

- When the files of a computer in your own network come through a VPN such as Tailscale, an orange line above the panel says so, because that can be many times slower. Point at it to see the direct address
  and how to get there. It works for `\\computer\share` and for drive letters, but not for paths with a number instead of a name.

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
