namespace AlesteCommander.Core.Files;

/// <summary>Folders that only the Explorer knows, such as "Network".</summary>
internal static class ShellFolder
{
    internal readonly record struct Item(string Name, string Path, bool IsFile);

    /// <summary>On a thread of its own, because the shell needs one of a special kind, and because it may take long.</summary>
    /// <param name="folder">One of the numbers of ShellSpecialFolderConstants.</param>
    internal static Task<List<Item>> ItemsAsync(int folder)
    {
        var done = new TaskCompletionSource<List<Item>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var found = new List<Item>();
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!)!;
                foreach (dynamic item in shell.NameSpace(folder).Items())
                    if (item.Path is string path) found.Add(new Item(item.Name as string ?? path, path, (bool)item.IsFileSystem));
            }
            catch (Exception) { } // whatever the shell and its extensions throw: there is just nothing more to show
            done.SetResult(found);
        }) { IsBackground = true, Name = "shell folder" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
