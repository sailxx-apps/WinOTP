using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace WinOTP.Services;

internal static class CodeClipboard
{
    private const string CopyIdFormat = "WinOTP.CodeCopyId";

    public static string Copy(string code)
    {
        var id = Guid.NewGuid().ToString("N");
        var package = new DataPackage();
        package.SetText(code);
        package.SetData(CopyIdFormat, id);
        if (!Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            throw new InvalidOperationException("Clipboard is busy. Try again.");
        return id;
    }

    public static async Task ClearIfCurrentAsync(string id, CancellationToken cancellationToken)
    {
        // The first read may render delayed clipboard data and advance the sequence.
        // Hold the clipboard open for the final sequence check and clear.
        for (var attempt = 0; attempt < 4 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                var sequence = GetClipboardSequenceNumber();
                var content = Clipboard.GetContent();
                if (!content.Contains(CopyIdFormat) || await content.GetDataAsync(CopyIdFormat) is not string current || current != id)
                    return;
                cancellationToken.ThrowIfCancellationRequested();
                if (sequence != 0 && OpenClipboard(0))
                {
                    try
                    {
                        if (GetClipboardSequenceNumber() == sequence && EmptyClipboard()) return;
                    }
                    finally { CloseClipboard(); }
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            await Task.Delay(50, cancellationToken);
        }
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
}
