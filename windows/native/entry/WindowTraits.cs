namespace DeepSeek.Cua.Windows;

// A tool window can belong to an application without being a launchable application itself.
internal readonly record struct WindowTraits(nint Owner, string? ClassName, bool Tool, bool Popup)
{
    internal bool Auxiliary => Tool || Owner != 0 || ClassName is "#32768" or "#32770";
    internal bool Discoverable(bool includeTools, bool visible, bool cloaked) =>
        visible && (!Tool || includeTools) && (!Auxiliary || !cloaked);

    internal static WindowTraits FromStyles(nint owner, string? className, long style, long extended) =>
        new(owner, className, (extended & 0x80) != 0, (style & 0x80000000L) != 0);
}
