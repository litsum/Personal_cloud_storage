using System.ComponentModel;
using System.Runtime.CompilerServices;
using TransferAssistant.Core;

namespace TransferAssistant.ViewModels;

/// <summary>
/// One row of the transfer list. Implements change notification so a running transfer can update
/// its own progress bar without rebuilding the whole list.
/// </summary>
public sealed class TransferRow(TransferItem item, string title, string detail, string actionLabel) : INotifyPropertyChanged
{
    private readonly object _sync = new();
    private long _lastBytes;
    private DateTimeOffset _lastSample = DateTimeOffset.MinValue;
    private double _bytesPerSecond;
    private CancellationTokenSource? _transferStop;
    private double _percent;
    private string _progressText = "";
    private string _detail = detail;
    private string _errorText = "";
    private bool _isBusy;

    public event PropertyChangedEventHandler? PropertyChanged;

    public TransferItem Item { get; private set; } = item;
    public string Title { get; } = title;
    public string ActionLabel { get; } = actionLabel;

    public string Detail => _detail;
    public double Percent => _percent;
    public string ProgressText => _progressText;
    public string ErrorText => _errorText;
    public bool HasError => _errorText.Length > 0;
    public bool IsBusy => _isBusy;

    /// <summary>Cancellation token that a running transfer should honour.</summary>
    public CancellationToken TransferToken
    {
        get
        {
            lock (_sync)
            {
                _transferStop ??= new CancellationTokenSource();
                return _transferStop.Token;
            }
        }
    }

    public void Refresh(TransferItem updated)
    {
        if (updated.Id != Item.Id) return;
        Item = updated;
    }

    public void UpdateDetail(string text) => Set(() => _detail, text, ref _detail, nameof(Detail));

    public void UpdateProgressText(string text) => Set(() => _progressText, text, ref _progressText, nameof(ProgressText));

    public void Begin(string text)
    {
        Set(() => _isBusy, true, ref _isBusy, nameof(IsBusy));
        UpdateDetail(text);
        Set(() => _errorText, "", ref _errorText, nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        UpdateProgressText("");
        Set(() => _percent, 0, ref _percent, nameof(Percent));
    }

    public void Complete(string text)
    {
        Set(() => _percent, 1, ref _percent, nameof(Percent));
        UpdateProgressText(text);
        UpdateDetail(text);
        Set(() => _isBusy, false, ref _isBusy, nameof(IsBusy));
    }

    public void Fail(string message)
    {
        Set(() => _errorText, message, ref _errorText, nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        UpdateProgressText("");
        UpdateDetail("失败 · 可重试");
        Set(() => _isBusy, false, ref _isBusy, nameof(IsBusy));
    }

    /// <summary>Releases the per-row cancellation source once a transfer attempt finished.</summary>
    public void EndTransfer()
    {
        lock (_sync)
        {
            if (_transferStop is { } stop)
            {
                _transferStop = null;
                try { stop.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
        _lastSample = DateTimeOffset.MinValue;
        _bytesPerSecond = 0;
    }

    public void Report(TransferProgress progress)
    {
        if (!_isBusy) return;
        var now = DateTimeOffset.UtcNow;
        double speed;
        lock (_sync)
        {
            if (_lastSample != DateTimeOffset.MinValue && progress.Transferred > _lastBytes)
            {
                var elapsed = (now - _lastSample).TotalSeconds;
                if (elapsed > 0.2)
                {
                    var sample = (progress.Transferred - _lastBytes) / elapsed;
                    // Smooth the instantaneous speed so the label does not flicker.
                    _bytesPerSecond = _bytesPerSecond <= 0 ? sample : _bytesPerSecond * 0.6 + sample * 0.4;
                    _lastSample = now;
                    _lastBytes = progress.Transferred;
                }
            }
            else
            {
                _lastSample = now;
                _lastBytes = progress.Transferred;
            }
            speed = _bytesPerSecond;
        }

        Set(() => _percent, progress.Fraction, ref _percent, nameof(Percent));
        var parts = new List<string>();
        if (progress.Total > 0)
        {
            parts.Add($"{progress.Fraction:P0}");
            parts.Add(progress.FormatTransferred());
            if (!progress.Legacy && progress.Total > TransferProgress.DefaultChunkSize)
                parts.Add(progress.FormatChunks(TransferProgress.DefaultChunkSize));
        }
        if (speed > 0) parts.Add(TransferProgress.FormatSpeed(speed));
        if (progress.Total > 0 && speed > 0)
            parts.Add(TransferProgress.FormatRemaining(progress.Total - progress.Transferred, speed));
        if (progress.HasResume) parts.Add($"已续传 {progress.Resumed} 字节起（{progress.ResumeFraction:P0}）");
        UpdateProgressText(string.Join(" · ", parts));
    }

    private void Set<T>(Func<T> read, T value, ref T field, string name)
    {
        if (EqualityComparer<T>.Default.Equals(read(), value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
