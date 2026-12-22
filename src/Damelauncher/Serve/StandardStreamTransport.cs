using System.Text;

namespace Damelauncher.Serve;

/// <summary>Talks to the program that started this one as a child process, over standard input and output.</summary>
internal sealed class StandardStreamTransport : IServeTransport
{
    private readonly StreamReader _input = new(Console.OpenStandardInput(), Encoding.UTF8);

    public TextWriter Output { get; } = new StreamWriter(
        Console.OpenStandardOutput(),
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        // Big enough for a whole batch of results, so each goes out in one write.
        bufferSize: 16 * 1024);

    public string? ReadLine()
    {
        try
        {
            return _input.ReadLine();
        }
        catch (IOException)
        {
            // A broken pipe ends the input the same as its end does.
            return null;
        }
    }

    public void Dispose()
    {
        // The streams are the process's own, and a read may still be waiting on the input.
    }
}
