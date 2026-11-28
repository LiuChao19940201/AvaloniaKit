using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using AvaloniaKit.Services;
using AvaloniaKit.ViewModels.UserControls.Ai;
using System;

namespace AvaloniaKit.Views.UserControls.Ai;

public partial class DeepSeekUserControl : UserControl
{
    private const double CancelDragThreshold = 60.0;

    private DeepSeekViewModel? _vm;
    private IInputPane? _inputPane;
    private bool _holdingVoice;
    private Point _holdStartPoint;

    public DeepSeekUserControl()
    {
        InitializeComponent();

        HoldToTalkArea.PointerPressed += OnHoldPointerPressed;
        HoldToTalkArea.PointerMoved += OnHoldPointerMoved;
        HoldToTalkArea.PointerReleased += OnHoldPointerReleased;
        HoldToTalkArea.PointerCaptureLost += OnHoldPointerCaptureLost;

        ChatInputBox.KeyDown += OnInputKeyDown;
        ChatInputBox.GotFocus += OnInputBoxGotFocus;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _inputPane = TopLevel.GetTopLevel(this)?.InputPane;
        if (_inputPane != null)
            _inputPane.StateChanged += OnInputPaneStateChanged;

        SoftKeyboardTracker.HeightChanged += OnSoftKeyboardHeightChanged;
        ApplyKeyboardInset();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_inputPane != null)
        {
            _inputPane.StateChanged -= OnInputPaneStateChanged;
            _inputPane = null;
        }
        SoftKeyboardTracker.HeightChanged -= OnSoftKeyboardHeightChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_vm != null)
        {
            _vm.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _vm.CopyToClipboardRequested -= OnCopyToClipboardRequested;
            _vm.FocusInputRequested -= OnFocusInputRequested;
        }

        base.OnDataContextChanged(e);

        _vm = DataContext as DeepSeekViewModel;
        if (_vm != null)
        {
            _vm.ScrollToBottomRequested += OnScrollToBottomRequested;
            _vm.CopyToClipboardRequested += OnCopyToClipboardRequested;
            _vm.FocusInputRequested += OnFocusInputRequested;
        }
    }

    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e) => ApplyKeyboardInset();

    private void OnSoftKeyboardHeightChanged(object? sender, double _) => ApplyKeyboardInset();

    private void OnInputBoxGotFocus(object? sender, FocusChangedEventArgs e)
    {
        ApplyKeyboardInset();
        ScrollChatToEnd();
    }

    private void OnFocusInputRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ChatInputBox.Focus();
            ApplyKeyboardInset();
        }, DispatcherPriority.Input);
    }

    private void ApplyKeyboardInset()
    {
        var paneHeight = _inputPane?.State == InputPaneState.Open
            ? _inputPane.OccludedRect.Height
            : 0;
        var imeHeight = SoftKeyboardTracker.CurrentHeightDip;
        var kbHeight = Math.Max(paneHeight, imeHeight);
        if (kbHeight <= 40)
            kbHeight = 0;

        KeyboardSpacer.Height = kbHeight;
        if (kbHeight > 0)
            ScrollChatToEnd();
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && _vm is { CanSendMessage: true })
        {
            e.Handled = true;
            _vm.SendTextMessageCommand.Execute(null);
        }
    }

    private void OnHoldPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (_vm == null) return;

        _holdingVoice = true;
        _holdStartPoint = e.GetPosition(this);
        e.Pointer.Capture(HoldToTalkArea);
        e.Handled = true;
        _vm.BeginHoldVoice();
    }

    private void OnHoldPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_holdingVoice || _vm == null) return;

        var current = e.GetPosition(this);
        var dy = _holdStartPoint.Y - current.Y;
        _vm.UpdateHoldCancelState(dy >= CancelDragThreshold);
        e.Handled = true;
    }

    private async void OnHoldPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_holdingVoice || _vm == null) return;

        _holdingVoice = false;
        if (e.Pointer.Captured == HoldToTalkArea)
            e.Pointer.Capture(null);
        e.Handled = true;
        await _vm.EndHoldVoiceAsync();
    }

    private async void OnHoldPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_holdingVoice || _vm == null) return;

        _holdingVoice = false;
        // 权限框或系统语音弹窗抢占焦点时，不要误判定为“上滑取消”，保留当前状态正常结束或交接结果
        await _vm.EndHoldVoiceAsync();
    }

    private void OnScrollToBottomRequested(object? sender, EventArgs e) => ScrollChatToEnd();

    private void ScrollChatToEnd()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ChatScrollViewer.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private async void OnCopyToClipboardRequested(object? sender, string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync(text);
    }
}
