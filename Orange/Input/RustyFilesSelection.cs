using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Orange.Core;

namespace Orange.Input;

/// <summary>
/// Asks a running rustyfiles which files the user points at: the item under the pointer when it is not selected,
/// else the selection (as Explorer's right click takes them). rustyfiles is not in the shell's window list that
/// <see cref="ExplorerSelection"/> reads, so it answers on a pipe of its own: "selection\n" in, one path per line out.
/// Must not run inside a hook callback (it waits up to about a second and a half).
/// </summary>
internal static class RustyFilesSelection
{
    public const string ProcessName = "rustyfiles.exe";

    public static IReadOnlyList<string> Get()
    {
        try
        {
            // Same name rustyfiles serves: rustyfiles-selection-<user name>-s<session>.
            var name = $"rustyfiles-selection-{Environment.UserName}-s{Process.GetCurrentProcess().SessionId}";
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut);
            pipe.Connect(500);
            pipe.Write(Encoding.UTF8.GetBytes("selection\n"));
            pipe.Flush();
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var list = new List<string>();
            while (reader.ReadLine() is { } line)
                if (line.Length > 0 && (File.Exists(line) || Directory.Exists(line))) list.Add(line);
            return list;
        }
        catch (Exception ex)
        {
            JobRunner.Log($"rustyfiles selection failed: {ex.Message}");
            return [];
        }
    }
}
