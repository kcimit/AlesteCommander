using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlesteCommander.Core.Scripting;

/// <summary>A PowerShell script in the scripts directory. Comment lines at its top may set name, description and icon.</summary>
public sealed record ScriptInfo(string Id, string Path, string Name, string Description, string Icon)
{
    public static List<ScriptInfo> Load(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.ps1").Select(path =>
        {
            string id = System.IO.Path.GetFileNameWithoutExtension(path);
            string Header(string key, IEnumerable<string> lines) => lines
                .Where(l => l.StartsWith($"# {key}:", StringComparison.OrdinalIgnoreCase)).Select(l => l[(key.Length + 3)..].Trim()).FirstOrDefault() ?? "";
            string[] top;
            try { top = File.ReadLines(path).Take(15).ToArray(); }
            catch (IOException) { top = []; }
            return new ScriptInfo(id, path, Header("name", top) is { Length: > 0 } name ? name : id, Header("description", top), Header("icon", top));
        }).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}

/// <summary>Answers the requests of a running script. Called on a background thread.</summary>
public interface IScriptBridge
{
    JsonNode? Handle(string method, JsonObject arguments);
    void Output(string line, bool isError);
}

/// <summary>
/// Runs scripts in a separate PowerShell process that talks to the commander over a private named pipe,
/// so a slow or broken script can never block or crash the file panels.
/// </summary>
public sealed class ScriptHost(IScriptBridge bridge)
{
    private static readonly Lazy<string> Shell = new(() =>
    {
        string core = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        return File.Exists(core) ? core : Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    });

    private static readonly Lazy<string> Bootstrap = new(() =>
    {
        using Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("bootstrap.ps1")!;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    });

    public async Task<int> RunAsync(string script, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct = default)
    {
        string pipeName = "AlesteCommander." + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var start = new ProcessStartInfo(Shell.Value)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Path.GetTempPath(),
        };
        // RemoteSigned: local scripts run, downloaded ones stay blocked until the user unblocks them.
        foreach (string part in new[] { "-NoLogo", "-NoProfile", "-ExecutionPolicy", "RemoteSigned", "-EncodedCommand" }) start.ArgumentList.Add(part);
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap.Value)));
        start.Environment["ALESTE_PIPE"] = pipeName;
        start.Environment["ALESTE_SCRIPT"] = script;
        start.Environment["ALESTE_ARGS"] = JsonSerializer.Serialize(arguments);

        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) bridge.Output(e.Data, false); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null && !e.Data.StartsWith("#< CLIXML")) bridge.Output(e.Data, true); };
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task serving = ServeAsync(pipe, stop.Token);
        try
        {
            await ProcessEnd.WaitAsync(process, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try { await serving.ConfigureAwait(false); } catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
        return process.ExitCode;
    }

    /// <summary>One JSON object per line in both directions.</summary>
    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var reply = new JsonObject();
            try
            {
                JsonObject request = JsonNode.Parse(line)!.AsObject();
                reply["result"] = bridge.Handle((string)request["method"]!, request["args"] as JsonObject ?? []);
            }
            catch (Exception e)
            {
                reply["error"] = e.Message;
            }
            await writer.WriteLineAsync(reply.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
        }
    }
}
