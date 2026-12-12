using System.ComponentModel;

namespace EasyGet.Services;

public enum DouyinDiscoveryType
{
    HotBoard,
    Search
}

public sealed record DouyinDiscoveryRequest(
    DouyinDiscoveryType Type,
    string OutputDirectory,
    string Keyword = "",
    int Limit = 30,
    int SearchMax = 50);

public sealed record DouyinDiscoveryResult(
    string DiscoveryType,
    string OutputFilePath,
    int ItemCount,
    IReadOnlyList<DouyinDiscoveryItem> Items,
    string Keyword = "",
    int? Limit = null,
    int? SearchMax = null);

public sealed record DouyinDiscoveryItem(
    string Word = "",
    long? HotValue = null,
    int? Position = null,
    string AwemeId = "",
    string Description = "",
    string AuthorNickname = "",
    string SecUid = "",
    string Url = "") : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _canAddToQueue;
    private string _queueStateText = "未入队";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;

            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public string QueueStateText
    {
        get => _queueStateText;
        set
        {
            if (string.Equals(_queueStateText, value, StringComparison.Ordinal))
                return;

            _queueStateText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(QueueStateText)));
        }
    }

    public bool CanAddToQueue
    {
        get => _canAddToQueue;
        set
        {
            if (_canAddToQueue == value)
                return;

            _canAddToQueue = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanAddToQueue)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
