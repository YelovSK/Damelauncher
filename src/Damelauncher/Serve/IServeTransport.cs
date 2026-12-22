namespace Damelauncher.Serve;

/// <summary>Carries serve mode's lines to and from the program it searches for.</summary>
internal interface IServeTransport : IDisposable
{
    /// <summary>Where messages go. Flushing sends what was written since the last flush.</summary>
    /// <remarks>Throws an <see cref="IOException"/> once the program is gone.</remarks>
    public TextWriter Output { get; }

    /// <summary>Waits for the next line the program sends.</summary>
    /// <returns>The line, or <see langword="null"/> once the program is gone.</returns>
    public string? ReadLine();
}
