namespace ZnakScanBridge.App;

/// <summary>
/// The «delete after processing» checkbox opens a modal confirmation. While the
/// dialog is up, the 2-second UI timer keeps running inside MessageBox's message
/// loop and <c>RefreshUi</c> would reset the checkbox from the config, where the
/// new value has not been saved yet. The decision is therefore captured before
/// the dialog and applied afterwards; it is never read back from the control.
/// </summary>
internal static class DeleteAfterProcessPrompt
{
    /// <summary>
    /// Enables deletion only when the user wanted it and explicitly confirmed.
    /// Turning the option off never asks and always stays off.
    /// </summary>
    public static bool Decide(bool wanted, bool confirmed) => wanted && confirmed;
}
