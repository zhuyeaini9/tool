using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyTexPacker.Models;

namespace MyTexPacker.Views;

public partial class AnimationWindow : Window
{
    private readonly List<(string Name, BitmapSource Image)> _frames = new();
    private readonly DispatcherTimer _timer = new();
    private int _currentIndex;
    private bool _isPlaying = true;

    public AnimationWindow(IReadOnlyList<SpriteItem> sprites)
    {
        InitializeComponent();

        foreach (var sp in sprites.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (sp.Pixels.Length == 0 || sp.OriginalWidth <= 0 || sp.OriginalHeight <= 0)
                continue;

            var bmp = BitmapSource.Create(
                sp.OriginalWidth, sp.OriginalHeight,
                96, 96, PixelFormats.Bgra32, null,
                sp.Pixels, sp.OriginalWidth * 4);
            bmp.Freeze();
            _frames.Add((sp.DisplayName, bmp));
        }

        _timer.Interval = TimeSpan.FromMilliseconds(1000.0 / 12.0);
        _timer.Tick += (_, _) => ShowNextFrame();

        if (_frames.Count > 0)
        {
            ShowFrame(0);
            _timer.Start();
        }
        else
        {
            FrameInfoText.Text = "无可用帧 / No frames";
        }

        Closed += (_, _) => _timer.Stop();
    }

    private void ShowNextFrame()
    {
        if (_frames.Count == 0) return;
        _currentIndex = (_currentIndex + 1) % _frames.Count;
        ShowFrame(_currentIndex);
    }

    private void ShowFrame(int idx)
    {
        var (name, img) = _frames[idx];
        FrameImage.Source = img;
        FrameInfoText.Text = $"[{idx + 1}/{_frames.Count}] {name} ({img.PixelWidth}×{img.PixelHeight})";
    }

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        _isPlaying = !_isPlaying;
        if (_isPlaying)
        {
            _timer.Start();
            PlayPauseBtn.Content = "暂停";
        }
        else
        {
            _timer.Stop();
            PlayPauseBtn.Content = "播放";
        }
    }

    private void FpsSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FpsLabel == null) return;
        int fps = Math.Max(1, (int)Math.Round(e.NewValue));
        FpsLabel.Text = fps.ToString();
        _timer.Interval = TimeSpan.FromMilliseconds(1000.0 / fps);
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PreviewScale == null) return;
        PreviewScale.ScaleX = e.NewValue;
        PreviewScale.ScaleY = e.NewValue;
    }
}
