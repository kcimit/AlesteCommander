using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using AlesteCommander.Controls;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Dialogs;

/// <summary>F3: the viewer in its own window. N and P step through the files of the directory, from an image only to other images, where Home and End lead to the first and the last one. Del deletes an image, F1 lists all keys.</summary>
public sealed class ViewerWindow : Window
{
    private readonly ViewerControl _viewer = new() { OwnsKeys = true };
    private readonly List<string> _files;
    private int _index;
    private Task _showing = Task.CompletedTask;
    private bool _isDeleting, _isClosed;
    private WindowStyle _styleBefore;
    private WindowState _stateBefore;

    public ViewerWindow(Window owner, IReadOnlyList<string> files, int index)
    {
        _files = [.. files];
        _index = index;
        Width = Math.Max(700, owner.ActualWidth * 0.75);
        Height = Math.Max(500, owner.ActualHeight * 0.85);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        this.SetResourceReference(BackgroundProperty, "Ac.Window");
        Content = _viewer;
        PreviewKeyDown += OnKey;
        Loaded += (_, _) => _showing = ShowAsync(0, false);
        _viewer.Followed += path => Title = path == _files[_index] ? OwnTitle : $"{NameOf(path)} – Viewer  [Backspace: back]";
        Closed += (_, _) => { _isClosed = true; _viewer.Dispose(); owner.Activate(); };
    }

    /// <summary>
    /// Deletes a file after asking in front of the window, and tells whether it is gone. The last argument is true for Shift+Del.
    /// Null where that makes no sense, as for the copy of a file in an archive.
    /// </summary>
    public Func<Window, string, bool, Task<bool>>? Delete { get; init; }

    /// <summary>What the title shows. In the recycle bin, files have other names than before.</summary>
    public Func<string, string> NameOf { get; init; } = PathUtil.FileName;

    /// <summary>
    /// A key that is held down waits until the image is on the screen. Otherwise its repetitions would cancel each other,
    /// and nothing would be seen before it is released.
    /// </summary>
    private void Step(int step, bool held)
    {
        if (!held || _showing.IsCompleted) _showing = ShowAsync(step, _viewer.IsImage);
    }

    /// <summary>Goes to the first or the last image. The one that is already shown stays as it is, with its zoom.</summary>
    private void StepToEnd(bool last)
    {
        // One step from the other end, because stepping goes round.
        int from = last ? 0 : _files.Count - 1, step = last ? -1 : 1, target = Next(from, step, true);
        if (!ViewerControl.IsImageFile(_files[target]) || (target == _index && _viewer.Path == _files[target])) return;
        _index = from;
        _showing = ShowAsync(step, true);
    }

    private int Next(int index, int step, bool imagesOnly)
    {
        int next = index;
        do next = (next + step + _files.Count) % _files.Count;
        while (imagesOnly && next != index && !ViewerControl.IsImageFile(_files[next]));
        return next;
    }

    private string OwnTitle => $"{NameOf(_files[_index])} – Viewer" + (_files.Count > 1 ? $"  [{_index + 1}/{_files.Count}]" : "");

    private bool MayDelete => Delete is not null && ViewerControl.IsImageFile(_files[_index]);

    /// <summary>Deletes the image that is seen and goes on to the next one.</summary>
    private async Task DeleteAsync(bool isReversed)
    {
        string path = _files[_index];
        // While the next image is being loaded, the one before it is still on the screen. A link may have led to another one.
        if (_isDeleting || !_showing.IsCompleted || _viewer.Path != path) return;
        _isDeleting = true;
        try { if (!await Delete!(this, path, isReversed) || _isClosed) return; }
        finally { _isDeleting = false; }
        int gone = _files.IndexOf(path);
        _files.RemoveAt(gone);
        if (gone != _index) // the user has gone on in the meantime
        {
            if (gone < _index) _index--;
            Title = OwnTitle;
        }
        else if (_files.Exists(ViewerControl.IsImageFile))
        {
            _index--; // the next one has moved up
            _showing = ShowAsync(1, true);
        }
        else Close();
    }

    private async Task ShowAsync(int step, bool imagesOnly)
    {
        _index = Next(_index, step, imagesOnly);
        Title = OwnTitle;
        await _viewer.OpenAsync(_files[_index]);
        _viewer.FocusContent();
        if (step == 0 || !_viewer.IsImage) return;
        int second = Next(_index, step, true);
        _viewer.LoadAhead([_files[second], _files[Next(second, step, true)]]);
        await Dispatcher.Yield(DispatcherPriority.Loaded); // after drawing
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F1 || !_viewer.IsFindField(e.OriginalSource)) e.Handled = HandleKey(key, Keyboard.Modifiers, e.IsRepeat);
    }

    /// <summary>Whoever adds a key here or in the control adds it to <see cref="ViewerKey.All"/> as well.</summary>
    internal bool HandleKey(Key key, ModifierKeys modifiers, bool isRepeat = false)
    {
        switch (key, modifiers)
        {
            case (Key.F1, 0): ShowKeys(); break;
            case (Key.Escape or Key.Q, 0): Close(); break;
            case (Key.N, 0) or (Key.Right, ModifierKeys.Alt): Step(1, isRepeat); break;
            case (Key.P, 0) or (Key.Left, ModifierKeys.Alt): Step(-1, isRepeat); break;
            case (Key.Back, 0) when _viewer.GoBack(): break;
            case (Key.PageDown or Key.Right or Key.Space, 0) when _viewer.IsImage: Step(1, isRepeat); break;
            case (Key.PageUp or Key.Left or Key.Back, 0) when _viewer.IsImage: Step(-1, isRepeat); break;
            case (Key.Home or Key.End, 0) when _viewer.IsImage: StepToEnd(key == Key.End); break;
            // Also an image that is damaged and therefore not shown. A key that is held down must not delete one after the other.
            case (Key.Delete, 0 or ModifierKeys.Shift) when MayDelete:
                if (!isRepeat) _ = DeleteAsync(modifiers == ModifierKeys.Shift);
                break;
            case (Key.Enter, ModifierKeys.Alt) or (Key.F11, 0): ToggleFullScreen(); break;
            default: return _viewer.HandleKey(key, modifiers);
        }
        return true;
    }

    /// <summary>The keys for what is shown at the moment.</summary>
    internal IEnumerable<ViewerKey> Keys => ViewerKey.All.Where(k => k.Key switch { Key.Delete => MayDelete, Key.Back => _viewer.CanGoBack, _ => (k.For & _viewer.Part) != 0 });

    /// <summary>F1: choosing a key is like pressing it.</summary>
    private void ShowKeys()
    {
        var items = Keys.Select(k => new PickerItem(k.Action, Right: k.Keys, Value: k)).ToList();
        if (PickerDialog.Pick(this, "Keys of the viewer (type to filter, Enter runs)", items)?.Value is ViewerKey key) Dispatcher.BeginInvoke(() => HandleKey(key.Key, key.Modifiers));
    }

    private void ToggleFullScreen()
    {
        if (WindowStyle == WindowStyle.None)
        {
            WindowStyle = _styleBefore;
            WindowState = _stateBefore;
            return;
        }
        (_styleBefore, _stateBefore) = (WindowStyle, WindowState);
        WindowState = WindowState.Normal; // otherwise the task bar stays visible
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
    }
}
