using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using MyTexPacker.Models;
using MyTexPacker.ViewModels;

namespace MyTexPacker.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _isPanning;
    private bool _isUpdatingFitZoom;
    private Point _panStartPoint;
    private double _panStartH;
    private double _panStartV;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher);
        DataContext = _vm;

        _vm.Sprites.CollectionChanged += Sprites_CollectionChanged;
        _vm.RecentProjects.CollectionChanged += (_, _) => RebuildRecentMenu();
        _vm.PropertyChanged += ViewModel_PropertyChanged;

        RebuildRecentMenu();

        Closed += (_, _) => _vm.Dispose();
    }

    private void RebuildRecentMenu()
    {
        MenuRecent.Items.Clear();

        if (_vm.RecentProjects.Count == 0)
        {
            MenuRecent.Items.Add(new MenuItem
            {
                Header = _vm.IsEnglish ? "(Empty)" : "(无最近记录)",
                IsEnabled = false
            });
            return;
        }

        for (int i = 0; i < _vm.RecentProjects.Count; i++)
        {
            string path = _vm.RecentProjects[i];
            string fileName = System.IO.Path.GetFileName(path);
            var item = new MenuItem
            {
                Header = $"{i + 1}. {fileName}",
                ToolTip = path,
                Tag = path
            };
            item.Click += RecentProjectItem_Click;
            MenuRecent.Items.Add(item);
        }

        MenuRecent.Items.Add(new Separator());
        var clearItem = new MenuItem
        {
            Header = _vm.IsEnglish ? "Clear Recent" : "清除最近记录"
        };
        clearItem.Click += (_, _) => _vm.ClearRecentProjects();
        MenuRecent.Items.Add(clearItem);
    }

    private async void RecentProjectItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string filePath }) return;
        if (!await ConfirmDiscardIfDirtyAsync()) return;

        if (!File.Exists(filePath))
        {
            MessageBox.Show(
                this,
                _vm.IsEnglish
                    ? $"Project file not found and removed from recent list:\n{filePath}"
                    : $"项目文件不存在，已从最近记录中移除：\n{filePath}",
                _vm.IsEnglish ? "File Not Found" : "文件不存在",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            _vm.RemoveRecentProject(filePath);
            return;
        }

        try
        {
            await _vm.LoadProjectAsync(filePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "打开失败 / Open Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Sprites_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        bool hasSprites = _vm.Sprites.Count > 0;
        EmptyDropHint.Visibility = hasSprites ? Visibility.Collapsed : Visibility.Visible;
        SpriteListBox.Visibility = hasSprites ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.PackResult)
            or nameof(MainViewModel.CurrentPage)
            or nameof(MainViewModel.ShowAllPages))
        {
            UpdatePreviewCanvas();
        }
    }

    private Brush GetCurrentPreviewBackgroundBrush() => _vm.BackgroundMode switch
    {
        PreviewBackgroundMode.White => Brushes.White,
        PreviewBackgroundMode.Magenta => new SolidColorBrush(Color.FromRgb(255, 0, 255)),
        PreviewBackgroundMode.Black => Brushes.Black,
        _ => (Brush)FindResource("CheckerboardBrush")
    };

    private void UpdatePreviewCanvas()
    {
        AtlasPagesContainer.Children.Clear();

        var result = _vm.PackResult;
        if (result == null || result.Pages.Count == 0)
        {
            PageSelectorPanel.Visibility = Visibility.Collapsed;
            return;
        }

        // Page selector only needed when multiple pages exist and "Show All" is unchecked
        if (_vm.PageCount > 1 && !_vm.ShowAllPages)
        {
            PageSelectorPanel.Visibility = Visibility.Visible;
            if (PageComboBox.Items.Count != _vm.PageCount)
            {
                PageComboBox.Items.Clear();
                for (int i = 0; i < _vm.PageCount; i++)
                    PageComboBox.Items.Add($"Page {i + 1}");
            }
            PageComboBox.SelectedIndex = _vm.SelectedPageIndex;
        }
        else
        {
            PageSelectorPanel.Visibility = Visibility.Collapsed;
        }

        IEnumerable<PackedPage> pagesToRender = _vm.ShowAllPages
            ? result.Pages
            : (_vm.CurrentPage != null ? [_vm.CurrentPage] : Array.Empty<PackedPage>());

        var bgBrush = GetCurrentPreviewBackgroundBrush();
        bool showOutlines = _vm.ShowOutlines;
        var strokeBrush = new SolidColorBrush(Color.FromArgb(220, 0, 210, 255));
        var fillBrush = new SolidColorBrush(Color.FromArgb(30, 0, 210, 255));
        strokeBrush.Freeze();
        fillBrush.Freeze();

        bool showPageHeaders = _vm.ShowAllPages && result.Pages.Count > 1;

        foreach (var page in pagesToRender)
        {
            if (page.PreviewImage == null) continue;

            if (showPageHeaders)
            {
                AtlasPagesContainer.Children.Add(new TextBlock
                {
                    Text = _vm.IsEnglish
                        ? $"Page {page.PageIndex + 1} ({page.Width} × {page.Height})"
                        : $"第 {page.PageIndex + 1} 页 ({page.Width} × {page.Height})",
                    FontSize = 11,
                    Foreground = Brushes.Gray,
                    Margin = new Thickness(0, page.PageIndex == 0 ? 0 : 12, 0, 4)
                });
            }

            var surface = new Grid { Width = page.Width, Height = page.Height };
            var img = new Image
            {
                Source = page.PreviewImage,
                Width = page.Width,
                Height = page.Height,
                Stretch = Stretch.None
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            surface.Children.Add(img);

            var overlay = new Canvas
            {
                Width = page.Width,
                Height = page.Height,
                Background = Brushes.Transparent,
                IsHitTestVisible = true
            };

            foreach (var sp in page.Sprites)
            {
                if (sp.Sprite.IdenticalTo != null) continue;

                var rect = new Rectangle
                {
                    Width = sp.Frame.Width,
                    Height = sp.Frame.Height,
                    Stroke = showOutlines ? strokeBrush : Brushes.Transparent,
                    StrokeThickness = showOutlines ? 1.0 : 0.0,
                    Fill = showOutlines ? fillBrush : Brushes.Transparent,
                    ToolTip = $"{sp.Sprite.ExportKey}\nFrame: ({sp.Frame.X}, {sp.Frame.Y}, {sp.Frame.Width}×{sp.Frame.Height})" +
                              (sp.Rotated ? "\nRotated: 90°" : "") +
                              (sp.Sprite.Trimmed ? $"\nTrimmed from {sp.Sprite.SourceWidth}×{sp.Sprite.SourceHeight}" : "")
                };
                Canvas.SetLeft(rect, sp.Frame.X);
                Canvas.SetTop(rect, sp.Frame.Y);
                overlay.Children.Add(rect);
            }

            surface.Children.Add(overlay);

            var border = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(204, 204, 204)),
                BorderThickness = new Thickness(1),
                Background = bgBrush,
                Child = surface,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            AtlasPagesContainer.Children.Add(border);
        }

        if (_vm.ShowAllPages)
        {
            ApplyFitToViewport();
        }
    }

    private void ApplyFitToViewport()
    {
        var result = _vm.PackResult;
        if (result == null || result.Pages.Count == 0) return;

        double availW = PreviewScrollViewer.ActualWidth - 48;
        double availH = PreviewScrollViewer.ActualHeight - 48;
        if (availW <= 20 || availH <= 20) return;

        double contentW = result.Pages.Max(p => (double)p.Width);
        double contentH = result.Pages.Sum(p => (double)p.Height) + (result.Pages.Count > 1 ? (result.Pages.Count - 1) * 28 : 0);
        if (contentW <= 0 || contentH <= 0) return;

        double fitZoom = Math.Min(1.0, Math.Min(availW / contentW, availH / contentH));
        _isUpdatingFitZoom = true;
        try
        {
            _vm.Zoom = Math.Clamp(fitZoom, 0.1, 4.0);
        }
        finally
        {
            _isUpdatingFitZoom = false;
        }
    }

    private void PreviewScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_vm.ShowAllPages)
            ApplyFitToViewport();
    }

    // ==================== Drag & Drop ====================
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            await _vm.AddFilesAsync(paths);
        }
    }

    // ==================== Left Panel Buttons ====================
    private async void AddImages_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            await _vm.AddFilesAsync(dlg.FileNames);
        }
    }

    private void EmptyDropHint_Click(object sender, MouseButtonEventArgs e)
        => AddImages_Click(sender, e);

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = _vm.IsEnglish ? "Select Image Folder" : "选择图片文件夹"
        };
        if (dlg.ShowDialog(this) == true)
        {
            await _vm.AddFilesAsync([dlg.FolderName]);
        }
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = SpriteListBox.SelectedItems.Cast<SpriteItem>().ToList();
        _vm.RemoveSprites(selected);
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        _vm.ClearAll();
    }

    // ==================== Right Panel & Export ====================
    private void BrowseSavePath_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = _vm.IsEnglish ? "Select Export Folder" : "选择导出保存路径"
        };
        if (!string.IsNullOrWhiteSpace(_vm.Options.SavePath))
            dlg.InitialDirectory = _vm.Options.SavePath;

        if (dlg.ShowDialog(this) == true)
        {
            _vm.Options.SavePath = dlg.FolderName;
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_vm.Options.SavePath))
            {
                BrowseSavePath_Click(sender, e);
                if (string.IsNullOrWhiteSpace(_vm.Options.SavePath))
                    return;
            }

            BtnExport.IsEnabled = false;
            var files = await _vm.ExportAsync();
            MessageBox.Show(
                this,
                _vm.IsEnglish
                    ? $"Export complete! {files.Count} file(s) saved to:\n{_vm.Options.SavePath}"
                    : $"导出成功！共生成 {files.Count} 个文件：\n{_vm.Options.SavePath}",
                _vm.IsEnglish ? "Export Complete" : "导出完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, _vm.IsEnglish ? "Export Error" : "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnExport.IsEnabled = true;
        }
    }

    // ==================== Center Preview Toolbar ====================
    private void SetBackgroundMode(PreviewBackgroundMode mode)
    {
        _vm.BackgroundMode = mode;
        var activeBorder = new SolidColorBrush(Color.FromRgb(51, 51, 51));
        var inactiveBorder = new SolidColorBrush(Color.FromRgb(187, 187, 187));

        SwatchChecker.BorderBrush = mode == PreviewBackgroundMode.Checkerboard ? activeBorder : inactiveBorder;
        SwatchChecker.BorderThickness = new Thickness(mode == PreviewBackgroundMode.Checkerboard ? 2 : 1);

        SwatchWhite.BorderBrush = mode == PreviewBackgroundMode.White ? activeBorder : inactiveBorder;
        SwatchWhite.BorderThickness = new Thickness(mode == PreviewBackgroundMode.White ? 2 : 1);

        SwatchMagenta.BorderBrush = mode == PreviewBackgroundMode.Magenta ? activeBorder : inactiveBorder;
        SwatchMagenta.BorderThickness = new Thickness(mode == PreviewBackgroundMode.Magenta ? 2 : 1);

        SwatchBlack.BorderBrush = mode == PreviewBackgroundMode.Black ? activeBorder : inactiveBorder;
        SwatchBlack.BorderThickness = new Thickness(mode == PreviewBackgroundMode.Black ? 2 : 1);

        var bg = GetCurrentPreviewBackgroundBrush();
        foreach (var child in AtlasPagesContainer.Children)
        {
            if (child is Border b)
                b.Background = bg;
        }
    }

    private void SwatchChecker_Click(object sender, MouseButtonEventArgs e) => SetBackgroundMode(PreviewBackgroundMode.Checkerboard);
    private void SwatchWhite_Click(object sender, MouseButtonEventArgs e) => SetBackgroundMode(PreviewBackgroundMode.White);
    private void SwatchMagenta_Click(object sender, MouseButtonEventArgs e) => SetBackgroundMode(PreviewBackgroundMode.Magenta);
    private void SwatchBlack_Click(object sender, MouseButtonEventArgs e) => SetBackgroundMode(PreviewBackgroundMode.Black);

    private void OutlineCheck_Changed(object sender, RoutedEventArgs e) => UpdatePreviewCanvas();
    private void ShowAllPages_Changed(object sender, RoutedEventArgs e) => UpdatePreviewCanvas();

    private void PageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PageComboBox.SelectedIndex >= 0)
            _vm.SelectedPageIndex = PageComboBox.SelectedIndex;
    }

    private void Animation_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Sprites.Count == 0)
        {
            MessageBox.Show(this,
                _vm.IsEnglish ? "Please add images first." : "请先添加图片。",
                _vm.IsEnglish ? "Animation Preview" : "动画预览",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = SpriteListBox.SelectedItems.Cast<SpriteItem>().ToList();
        var frames = selected.Count > 1 ? selected : _vm.Sprites.ToList();
        var win = new AnimationWindow(frames) { Owner = this };
        win.ShowDialog();
    }

    // ==================== Zoom & Pan ====================
    private void PreviewScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm.ShowAllPages && !_isUpdatingFitZoom)
            _vm.ShowAllPages = false;

        double factor = e.Delta > 0 ? 1.15 : (1.0 / 1.15);
        _vm.Zoom = Math.Clamp(_vm.Zoom * factor, 0.1, 4.0);
        e.Handled = true;
    }

    private void PreviewScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm.CurrentPage == null) return;
        _isPanning = true;
        _panStartPoint = e.GetPosition(PreviewScrollViewer);
        _panStartH = PreviewScrollViewer.HorizontalOffset;
        _panStartV = PreviewScrollViewer.VerticalOffset;
        PreviewScrollViewer.Cursor = Cursors.Hand;
    }

    private void PreviewScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        var pos = e.GetPosition(PreviewScrollViewer);
        PreviewScrollViewer.ScrollToHorizontalOffset(_panStartH - (pos.X - _panStartPoint.X));
        PreviewScrollViewer.ScrollToVerticalOffset(_panStartV - (pos.Y - _panStartPoint.Y));
    }

    private void PreviewScrollViewer_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isPanning = false;
        PreviewScrollViewer.Cursor = Cursors.Arrow;
    }

    // ==================== Menu Actions & Shortcuts ====================
    private async Task<bool> ConfirmDiscardIfDirtyAsync()
    {
        if (!_vm.IsDirty) return true;

        var res = MessageBox.Show(
            this,
            _vm.IsEnglish
                ? "The project has unsaved changes. Save before continuing?"
                : "当前项目有未保存的修改，是否先保存？",
            _vm.IsEnglish ? "Unsaved Changes" : "未保存的修改",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Cancel) return false;
        if (res == MessageBoxResult.Yes)
        {
            if (string.IsNullOrEmpty(_vm.ProjectFilePath))
            {
                var dlg = new SaveFileDialog
                {
                    Filter = "Free Texture Packer Project (*.ftpp)|*.ftpp",
                    FileName = "untitled.ftpp"
                };
                if (dlg.ShowDialog(this) != true)
                    return false;
                await _vm.SaveProjectAsync(dlg.FileName);
            }
            else
            {
                await _vm.SaveProjectAsync(_vm.ProjectFilePath);
            }
        }
        return true;
    }

    private async void MenuNew_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardIfDirtyAsync()) return;
        _vm.ResetNewProject();
    }

    private async void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardIfDirtyAsync()) return;

        var dlg = new OpenFileDialog
        {
            Filter = "Free Texture Packer Project (*.ftpp)|*.ftpp|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                await _vm.LoadProjectAsync(dlg.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "打开失败 / Open Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_vm.IsDirty) return;

        var res = MessageBox.Show(
            this,
            _vm.IsEnglish
                ? "The project has unsaved changes. Save before exiting?"
                : "当前项目有未保存的修改，退出前是否保存？",
            _vm.IsEnglish ? "Unsaved Changes" : "未保存的修改",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }

        if (res == MessageBoxResult.Yes)
        {
            string? path = _vm.ProjectFilePath;
            if (string.IsNullOrEmpty(path))
            {
                var dlg = new SaveFileDialog
                {
                    Filter = "Free Texture Packer Project (*.ftpp)|*.ftpp",
                    FileName = "untitled.ftpp"
                };
                if (dlg.ShowDialog(this) != true)
                {
                    e.Cancel = true;
                    return;
                }
                path = dlg.FileName;
            }
            _vm.SaveProjectAsync(path).GetAwaiter().GetResult();
        }
    }

    private async void MenuSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.ProjectFilePath))
        {
            MenuSaveAs_Click(sender, e);
            return;
        }
        await _vm.SaveProjectAsync(_vm.ProjectFilePath);
    }

    private async void MenuSaveAs_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Free Texture Packer Project (*.ftpp)|*.ftpp",
            FileName = "untitled.ftpp"
        };
        if (dlg.ShowDialog(this) == true)
        {
            await _vm.SaveProjectAsync(dlg.FileName);
        }
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => Close();

    private async void ReloadAll_Click(object sender, RoutedEventArgs e) => await _vm.ReloadAllSpritesAsync();
    private async void Repack_Click(object sender, RoutedEventArgs e) => await _vm.TriggerRepackAsync();

    private void MenuLangZh_Click(object sender, RoutedEventArgs e) => ApplyLanguage(false);
    private void MenuLangEn_Click(object sender, RoutedEventArgs e) => ApplyLanguage(true);

    private void ApplyLanguage(bool english)
    {
        _vm.IsEnglish = english;
        MenuLangZh.IsChecked = !english;
        MenuLangEn.IsChecked = english;

        MenuFile.Header = english ? "File" : "文件";
        MenuNew.Header = english ? "New Project" : "新建项目";
        MenuOpen.Header = english ? "Open Project (.ftpp)..." : "打开项目 (.ftpp)...";
        MenuRecent.Header = english ? "Recent Projects" : "最近打开";
        MenuSave.Header = english ? "Save Project" : "保存项目";
        MenuSaveAs.Header = english ? "Save As..." : "另存为...";
        MenuExit.Header = english ? "Exit" : "退出";
        RebuildRecentMenu();

        MenuActions.Header = english ? "Actions" : "动作";
        MenuAddImages.Header = english ? "Add Images..." : "添加图片...";
        MenuAddFolder.Header = english ? "Add Folder..." : "添加文件夹...";
        MenuDelete.Header = english ? "Delete Selected" : "删除选中";
        MenuClear.Header = english ? "Clear All" : "清除全部";
        MenuReloadAll.Header = english ? "Reload All Images" : "重新加载所有图片";
        MenuExport.Header = english ? "Export Atlas" : "导出图集";

        MenuTools.Header = english ? "Tools" : "工具";
        MenuRepack.Header = english ? "Repack Now" : "立即重新打包";
        MenuAutoWatch.Header = english ? "Auto-Watch File Changes (Blender Hot Reload)" : "自动监听文件变化 (Blender热重载)";

        MenuLanguage.Header = english ? "Language" : "语言";
        MenuHelp.Header = english ? "Help" : "帮助";
        MenuAbout.Header = english ? "About" : "关于";

        BtnAddImages.Content = english ? "Add images" : "添加图片";
        BtnAddFolder.Content = english ? "Add folder" : "添加文件夹";
        BtnDelete.Content = english ? "Delete" : "删除";
        BtnClear.Content = english ? "Clear" : "清除";
        TxtDropHint.Text = english ? "Drop images here" : "拖拽图片到此处";

        LblShowAllPages.Text = english ? "Show all:" : "显示全部图片:";
        LblOutline.Text = english ? "Outlines:" : "轮廓:";
        LblZoom.Text = english ? "Zoom:" : "放大:";
        BtnAnimation.Content = english ? "Animation" : "动画";
        UpdatePreviewCanvas();

        LblTextureName.Text = english ? "Texture name:" : "纹理名称:";
        LblTextureFormat.Text = english ? "Texture format:" : "纹理格式:";
        LblRemoveExt.Text = english ? "Remove ext:" : "移除文件后缀:";
        LblPrependFolder.Text = english ? "Prepend folder:" : "前置文件夹名称:";
        LblBase64.Text = english ? "Base64 export" : "导出base64";
        LblScale.Text = english ? "Scale:" : "放大:";
        LblFilter.Text = english ? "Filter:" : "滤镜:";
        LblFormat.Text = english ? "Format:" : "格式:";
        LblSavePath.Text = english ? "Save path" : "保存路径";
        BtnExport.Content = english ? "Export" : "导出";
        LblWidth.Text = english ? "Width:" : "宽:";
        LblHeight.Text = english ? "Height:" : "高:";
        LblFixedSize.Text = english ? "Fixed size:" : "固定尺寸:";
        LblPowerOfTwo.Text = english ? "Power of 2:" : "二次幂:";
        LblPadding.Text = english ? "Padding:" : "内边距:";
        LblExtrude.Text = english ? "Extrude:" : "拉伸:";
        LblAllowRotation.Text = english ? "Allow rotation:" : "允许旋转:";
        LblAllowTrim.Text = english ? "Allow trim:" : "允许修剪:";
        LblTrimMode.Text = english ? "Trim mode:" : "修剪模式:";
        LblAlphaThreshold.Text = english ? "Alpha threshold:" : "透明度阈值:";
        LblDetectIdentical.Text = english ? "Detect identical:" : "相同检测:";
        LblPacker.Text = english ? "Packer:" : "打包:";
        LblMethod.Text = english ? "Method:" : "方法:";
    }

    private void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            this,
            "MyTexPacker (C# / WPF)\n\n" +
            "高稳定性 Free Texture Packer 重写版本。\n" +
            "• 全内存解码，绝不锁定磁盘图片文件\n" +
            "• 防抖异步文件监听 + 写入重试，专为 Blender 频繁重新导出优化\n" +
            "• 全后台多线程打包，界面永不卡死",
            "关于 / About",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && SpriteListBox.IsKeyboardFocusWithin)
        {
            DeleteSelected_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            await _vm.ReloadAllSpritesAsync();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.N:
                    MenuNew_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.O:
                    MenuOpen_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.S:
                    MenuSave_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.E:
                    Export_Click(sender, e);
                    e.Handled = true;
                    break;
            }
        }
    }
}
