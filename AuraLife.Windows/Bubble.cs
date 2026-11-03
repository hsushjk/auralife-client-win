using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace AuraLife.Windows;

// 乐观气泡：POST 只回 {ok}，真消息等 SSE；失败留着原样重试
public sealed class Outbox
{
    public string Kind { get; init; } = "text";
    public string Text { get; init; } = "";
    public string B64 { get; init; } = "";
    public string Mime { get; init; } = "image/png";
    public string Name { get; init; } = "image";
    public int Dur { get; init; }
    public string StickerMd5 { get; init; } = "";

    public string Label => Kind switch
    {
        "image" => "[图片]",
        "voice" => Dur > 0 ? $"[语音 {Dur}″]" : "[语音]",
        "sticker" => "[表情]",
        "file" => $"[文件] {Name}",
        _ => Text,
    };
}

// 列表一行：消息气泡或跨天分隔（同一模板两套外观），可变字段才通知
public sealed class Bubble : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "text";
    // Text 原始文字（复制用），Body 是省略后的显示文案
    public string Text { get; init; } = "";
    public string Body { get; init; } = "";
    public string Clock { get; init; } = "";
    public HorizontalAlignment Align { get; init; } = HorizontalAlignment.Left;

    // 老消息内联 base64，新消息走 MediaId
    public string Voice { get; init; } = "";
    public int VoiceTotalSec { get; init; }
    public string VoiceLenIdle { get; init; } = "";
    public Visibility VoiceVisibility { get; init; } = Visibility.Collapsed;

    public string MediaId { get; init; } = "";

    public Visibility PlainTextVisibility { get; init; } = Visibility.Visible;

    public string FileName { get; init; } = "";
    public string FileSizeText { get; init; } = "";
    public Visibility FileVisibility { get; init; } = Visibility.Collapsed;

    private bool _fileBusy;
    public bool FileBusy
    {
        get => _fileBusy;
        set
        {
            _fileBusy = value;
            Raise(nameof(FileBusy));
            Raise(nameof(FileBtnText));
            Raise(nameof(FileEnabled));
        }
    }

    public bool FileEnabled => !_fileBusy;

    private string _fileBtnText = "";
    public string FileBtnText
    {
        get => _fileBtnText;
        set { _fileBtnText = value; Raise(nameof(FileBtnText)); }
    }

    public bool IsDivider { get; init; }
    public string DividerText { get; init; } = "";
    public Visibility DividerVisibility => IsDivider ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ContentVisibility => IsDivider ? Visibility.Collapsed : Visibility.Visible;

    public Visibility CopyVisibility =>
        !IsDivider && Kind == "text" && Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SaveImageVisibility =>
        !IsDivider && Kind is "image" or "sticker" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SaveVoiceVisibility =>
        !IsDivider && Kind == "voice" ? Visibility.Visible : Visibility.Collapsed;

    public Outbox? Out { get; init; }

    private Brush _bg = Brushes.Transparent;
    public Brush Bg
    {
        get => _bg;
        set { _bg = value; Raise(nameof(Bg)); }
    }

    private string _voiceLen = "";
    public string VoiceLen
    {
        get => _voiceLen;
        set { _voiceLen = value; Raise(nameof(VoiceLen)); }
    }

    private double _voiceProgress;
    public double VoiceProgress
    {
        get => _voiceProgress;
        set { _voiceProgress = value; Raise(nameof(VoiceProgress)); }
    }

    private bool _voicePlaying;
    public bool VoicePlaying
    {
        get => _voicePlaying;
        set
        {
            _voicePlaying = value;
            Raise(nameof(VoicePlaying));
            Raise(nameof(VoiceBarVisibility));
        }
    }

    public Visibility VoiceBarVisibility => _voicePlaying ? Visibility.Visible : Visibility.Collapsed;

    private ImageSource? _pic;
    public ImageSource? Pic
    {
        get => _pic;
        set
        {
            _pic = value;
            Raise(nameof(Pic));
            Raise(nameof(PicVisibility));
            Raise(nameof(TextVisibility));
        }
    }

    public Visibility PicVisibility => _pic is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility TextVisibility => _pic is null ? PlainTextVisibility : Visibility.Collapsed;

    private bool _failed;
    public bool Failed
    {
        get => _failed;
        private set
        {
            _failed = value;
            Raise(nameof(Failed));
            Raise(nameof(RetryVisibility));
        }
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        private set
        {
            _statusText = value;
            Raise(nameof(StatusText));
            Raise(nameof(StatusVisibility));
        }
    }

    private string _statusTip = "";
    public string StatusTip
    {
        get => _statusTip;
        private set { _statusTip = value; Raise(nameof(StatusTip)); }
    }

    private Brush _statusBrush = Theme.Brush("Dim");
    public Brush StatusBrush
    {
        get => _statusBrush;
        private set { _statusBrush = value; Raise(nameof(StatusBrush)); }
    }

    public Visibility StatusVisibility => _statusText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RetryVisibility => _failed ? Visibility.Visible : Visibility.Collapsed;

    // 失败会改 Bg，留一份常态底色还原
    public Brush NormalBg { get; init; } = Brushes.Transparent;

    // 失败态固定灰底红字，不随主题
    private static readonly Brush FailBg = Literal(0x3A, 0x3F, 0x46);
    private static readonly Brush FailBrush = Literal(0xD9, 0x3B, 0x3B);

    private static Brush Literal(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void MarkSending()
    {
        Failed = false;
        Bg = NormalBg;
        StatusBrush = Theme.Brush("Dim");
        StatusTip = "";
        StatusText = "发送中…";
    }

    public void MarkFailed(string? reason = null)
    {
        Failed = true;
        Bg = FailBg;
        StatusBrush = FailBrush;
        var r = string.IsNullOrWhiteSpace(reason) ? "" : reason!.Trim();
        if (r.Length > 60) r = r[..57] + "…";
        StatusText = r.Length > 0 ? "发送失败：" + r : "发送失败";
        StatusTip = r.Length > 0 ? r : "没发出去，点「重试」再发一次";
    }

    public void MarkSent()
    {
        Failed = false;
        Bg = NormalBg;
        StatusText = "";
        StatusTip = "";
    }

    public static Bubble Divider(string text) => new()
    {
        Id = "divider:" + text,
        IsDivider = true,
        DividerText = text,
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
