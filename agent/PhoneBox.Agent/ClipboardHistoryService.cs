namespace PhoneBox.Agent;

public sealed record ClipboardHistoryItem(string Text);
public sealed record ClipboardHistoryResponse(string Status, IReadOnlyList<ClipboardHistoryItem> Items, int Skipped);

/// <summary>
/// Reads recent text items from Windows Clipboard History (WinRT) on demand.
/// Never persists clipboard contents; enforces item/total byte caps and timeouts.
/// </summary>
public sealed class ClipboardHistoryService(ConfigStore config)
{
    private const int MaxItems = 20;
    private const int MaxItemChars = 32_768;
    private const int MaxTotalChars = 131_072;

    public async Task<ClipboardHistoryResponse> ReadAsync(CancellationToken ct)
    {
        var cfg = config.Get();
        if (!cfg.QuickBar.Enabled || !cfg.QuickBar.AllowClipboardHistory)
            return new("disabled", [], 0);

#if WINDOWS
        try
        {
            if (!Windows.ApplicationModel.DataTransfer.Clipboard.IsHistoryEnabled())
                return new("disabled", [], 0);

            using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            overall.CancelAfter(TimeSpan.FromSeconds(2));

            var result = await Windows.ApplicationModel.DataTransfer.Clipboard.GetHistoryItemsAsync()
                .AsTask(overall.Token);

            if (result.Status != Windows.ApplicationModel.DataTransfer.ClipboardHistoryItemsResultStatus.Success)
                return new("unavailable", [], 0);

            var items = new List<ClipboardHistoryItem>();
            var skipped = 0;
            var totalChars = 0;

            foreach (var entry in result.Items.OrderByDescending(i => i.Timestamp))
            {
                if (items.Count >= MaxItems || overall.IsCancellationRequested) break;
                try
                {
                    if (!entry.Content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                        continue;
                    using var perItem = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                    perItem.CancelAfter(500);
                    var text = await entry.Content.GetTextAsync().AsTask(perItem.Token);
                    if (string.IsNullOrEmpty(text)) continue;
                    if (text.Length > MaxItemChars || totalChars + text.Length > MaxTotalChars)
                    {
                        skipped++;
                        continue;
                    }
                    totalChars += text.Length;
                    items.Add(new ClipboardHistoryItem(text));
                }
                catch { skipped++; }
            }

            return new("ready", items, skipped);
        }
        catch
        {
            return new("unavailable", [], 0);
        }
#else
        await Task.CompletedTask;
        return new("unavailable", [], 0);
#endif
    }
}
