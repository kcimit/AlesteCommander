using System.IO;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Core.Files;

/// <summary>
/// Asks a drive or share only once whether it is there, because each question to one that is not takes seconds. One that only refuses
/// to show its root is there: the user may have rights for the directories below.
/// </summary>
internal sealed class Roots
{
    private readonly Dictionary<string, bool> _answers = new(StringComparer.OrdinalIgnoreCase);

    public bool Answers(string path)
    {
        string root = Path.GetPathRoot(path) ?? "";
        if (!_answers.TryGetValue(root, out bool answers)) _answers[root] = answers = FileReader.WhySilent(root) is null;
        return answers;
    }
}
