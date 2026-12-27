namespace PcRemote;

internal static class ClipboardController
{
    private const int MaxChars = 65_536;

    private static T RunOnSta<T>(Func<T> action, T fallback)
    {
        T result = fallback;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(1500) || error != null)
            return fallback;
        return result;
    }

    public static string GetText() => RunOnSta(() =>
    {
        if (!Clipboard.ContainsText()) return "";
        string text = Clipboard.GetText() ?? "";
        return text.Length <= MaxChars ? text : text[..MaxChars];
    }, "");

    public static bool SetText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string trimmed = text.Length <= MaxChars ? text : text[..MaxChars];
        return RunOnSta(() =>
        {
            Clipboard.SetText(trimmed);
            return true;
        }, false);
    }
}
