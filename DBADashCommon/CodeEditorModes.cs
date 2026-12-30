namespace DBADashGUI.SchemaCompare
{
    /// <summary>
    /// The language to show text as in the code viewer.  Here rather than in the editor control so a report definition can
    /// name one without taking a UI framework with it.
    /// </summary>
    public enum CodeEditorModes
    {
        SQL,
        PowerShell,
        None,
        XML,
        Json,
        Markdown
    }
}
