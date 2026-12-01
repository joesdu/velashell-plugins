using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;

namespace VelaShell.Plugin.DockerPanel.Ui.Pages;

/// <summary>
/// 容器文件页的视图。
/// <para>
/// 代码后置做两件视图模型做不了的事:把编辑器的光标位置报给状态条,
/// 以及接住拖进来的文件 —— 拖放的事件与数据格式只有控件层看得到。
/// </para>
/// </summary>
public sealed partial class ContainerFilesView : UserControl
{
    /// <summary>建视图。</summary>
    public ContainerFilesView()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private TextBox? _editor;
    // 行首偏移表(第 i 行从 _lineStarts[i] 开始),只在文本变了时重建一次;
    // 光标移动走二分查找。早先每次光标移动都从头数一遍换行符 —— 在一个两万行的文件尾部按方向键,
    // 每一下都是一次全文扫描。
    private readonly List<int> _lineStarts = [0];
    private string? _indexedText;

    /// <inheritdoc />
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        // 视图在页签之间切来切去时会反复 Loaded / Unloaded:每次都 += 的话,
        // 同一个处理器挂上好几份,光标每动一下就报好几次。
        DetachEditor();
        if (this.FindControl<TextBox>("Editor") is { } editor)
        {
            _editor = editor;
            // 光标位置要在**每次选区变化**时报,不只是敲字时 —— 点一下也会移动光标。
            editor.PropertyChanged += OnEditorPropertyChanged;
        }
    }

    /// <inheritdoc />
    protected override void OnUnloaded(RoutedEventArgs e)
    {
        DetachEditor();
        base.OnUnloaded(e);
    }

    private void DetachEditor()
    {
        if (_editor is { } editor)
        {
            editor.PropertyChanged -= OnEditorPropertyChanged;
            _editor = null;
        }
    }

    private void OnEditorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == TextBox.CaretIndexProperty
            && sender is TextBox editor
            && DataContext is ContainerFilesViewModel viewModel)
        {
            ReportCaret(viewModel, editor);
        }
    }

    private void ReportCaret(ContainerFilesViewModel viewModel, TextBox editor)
    {
        string text = editor.Text ?? "";
        if (!ReferenceEquals(text, _indexedText))
        {
            _lineStarts.Clear();
            _lineStarts.Add(0);
            for (int i = text.IndexOf('\n'); i >= 0; i = text.IndexOf('\n', i + 1))
            {
                _lineStarts.Add(i + 1);
            }
            _indexedText = text;
        }
        int caret = Math.Clamp(editor.CaretIndex, 0, text.Length);
        (int line, int column) = LocateCaret(_lineStarts, caret);
        viewModel.ReportCaret(line, column);
    }

    /// <summary>在行首偏移表里二分出光标所在的行与列(都从 1 开始)。</summary>
    internal static (int Line, int Column) LocateCaret(IReadOnlyList<int> lineStarts, int caret)
    {
        int lo = 0;
        int hi = lineStarts.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (lineStarts[mid] <= caret)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return (lo + 1, caret - lineStarts[lo] + 1);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool acceptable = DataContext is ContainerFilesViewModel && ContainerFilesViewModel.CanPickFiles
                          && e.DataTransfer.TryGetFiles()?.Length > 0;
        e.DragEffects = acceptable ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not ContainerFilesViewModel viewModel)
        {
            return;
        }
        // 只接第一个:一次拖十个文件进容器,失败到一半留下的半套文件比什么都不做更糟。
        IStorageFile? file = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault();
        if (file is not null)
        {
            _ = viewModel.UploadDroppedAsync(file);
        }
        e.Handled = true;
    }
}
