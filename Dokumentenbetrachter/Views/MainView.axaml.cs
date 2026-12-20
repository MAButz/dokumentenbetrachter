using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Dokumentenbetrachter.Controls;
using Dokumentenbetrachter.Documents;
using Dokumentenbetrachter.ViewModels;

namespace Dokumentenbetrachter.Views;

public partial class MainView : UserControl
{
    // Below this width (phones) the sidebar overlays the document instead of shrinking it.
    private const double CompactWidth = 700;

    private const string DocxMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private static readonly FilePickerFileType s_documents = new("Dokumente (PDF, Word)")
    {
        Patterns = ["*.pdf", "*.docx"],
        MimeTypes = ["application/pdf", DocxMimeType],
        AppleUniformTypeIdentifiers = ["com.adobe.pdf", "org.openxmlformats.wordprocessingml.document"],
    };

    private static readonly FilePickerFileType s_pdfFiles = new("PDF-Dokumente")
    {
        Patterns = ["*.pdf"],
        MimeTypes = ["application/pdf"],
        AppleUniformTypeIdentifiers = ["com.adobe.pdf"],
    };

    private static readonly FilePickerFileType s_docxFiles = new("Word-Dokumente")
    {
        Patterns = ["*.docx"],
        MimeTypes = [DocxMimeType],
        AppleUniformTypeIdentifiers = ["org.openxmlformats.wordprocessingml.document"],
    };

    private MainViewModel? _subscribedViewModel;
    private Control? _fieldEditor;
    private FormField? _editedField;

    public MainView()
    {
        InitializeComponent();

        FindBar.PropertyChanged += (_, e) => FocusWhenShown(e, SearchBox);
        PasswordPrompt.PropertyChanged += (_, e) => FocusWhenShown(e, PasswordBox);
        View.FormFieldActivated += OnFormFieldActivated;
        View.SelectionChanged += (_, _) => SelectionBar.IsVisible = View.HasTouchSelection;
        // Keep an open field editor on its field while the page scrolls or zooms underneath
        // (also when the on-screen keyboard resizes the view).
        View.ViewChanged += (_, _) =>
        {
            if (_fieldEditor is { } editor && _editedField is { } field)
                PlaceFieldEditor(editor, View.GetFieldBounds(field));
        };
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Subscribe(ViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { } backSource) backSource.BackRequested -= OnBackRequested;
        SheetCard.RemoveHandler(Button.ClickEvent, OnSheetItemClick);
        base.OnDetachedFromVisualTree(e);
        // The view model outlives the view (Android re-creates views); do not keep the view alive through it.
        Subscribe(null);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is { } backSource) backSource.BackRequested += OnBackRequested;
        SheetCard.AddHandler(Button.ClickEvent, OnSheetItemClick);
        Subscribe(ViewModel);
    }

    /// <summary>Connects this view to a view model (or disconnects it, with null).</summary>
    private void Subscribe(MainViewModel? viewModel)
    {
        if (ReferenceEquals(viewModel, _subscribedViewModel)) return;
        if (_subscribedViewModel is { } previous)
        {
            previous.ContentChanged -= OnContentChanged;
            previous.NavigationRequested -= OnNavigationRequested;
            if (previous.LoseChangesConfirmation == ConfirmLoseChangesAsync) previous.LoseChangesConfirmation = null;
        }
        _subscribedViewModel = viewModel;
        if (viewModel is not null)
        {
            viewModel.ContentChanged += OnContentChanged;
            viewModel.NavigationRequested += OnNavigationRequested;
            viewModel.LoseChangesConfirmation = ConfirmLoseChangesAsync;
        }
    }

    // ------------------------------------------------------------ unsaved changes

    private TaskCompletionSource<string>? _unsavedChoice;

    /// <summary>
    /// Call before anything that would drop the current document. If form fields were filled
    /// in and not saved, asks what to do. Returns true if it is fine to go ahead.
    /// </summary>
    public async Task<bool> ConfirmLoseChangesAsync()
    {
        await CloseFieldEditorAsync(commit: true); // a field still being typed in counts, too
        if (ViewModel is not { HasUnsavedChanges: true } viewModel) return true;
        if (_unsavedChoice is not null) return false; // already asking

        _unsavedChoice = new TaskCompletionSource<string>();
        UnsavedPrompt.IsVisible = true;
        string choice;
        try
        {
            choice = await _unsavedChoice.Task;
        }
        finally
        {
            UnsavedPrompt.IsVisible = false;
            _unsavedChoice = null;
        }

        if (choice == "discard") return true;
        if (choice != "save") return false;

        // Go ahead only if the save really happened (the file dialog can be cancelled, writing can fail).
        await PickAndSaveAsync();
        return !viewModel.HasUnsavedChanges;
    }

    private void OnUnsavedSaveClick(object? sender, RoutedEventArgs e) => _unsavedChoice?.TrySetResult("save");

    private void OnUnsavedDiscardClick(object? sender, RoutedEventArgs e) => _unsavedChoice?.TrySetResult("discard");

    private void OnUnsavedCancelClick(object? sender, RoutedEventArgs e) => _unsavedChoice?.TrySetResult("cancel");

    private void OnContentChanged(object? sender, EventArgs e) => View.InvalidateContent();

    // ------------------------------------------------------------------ navigation

    private void OnNavigationRequested(int pageIndex, double? top)
    {
        View.ScrollToPage(pageIndex, top);
        CloseSidebarIfOverlaying();
    }

    // Selecting an entry navigates; tapping the entry that is already selected must do so again.
    private void OnOutlineTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { SelectedOutlineItem: { } item } viewModel) viewModel.NavigateTo(item);
    }

    private void OnThumbnailTapped(object? sender, TappedEventArgs e) => CloseSidebarIfOverlaying();

    /// <summary>On narrow screens the sidebar covers the document, so get it out of the way once a target was picked.</summary>
    private void CloseSidebarIfOverlaying()
    {
        if (Split.DisplayMode == SplitViewDisplayMode.Overlay && ViewModel is { } viewModel)
            viewModel.IsSidebarOpen = false;
    }

    private static void FocusWhenShown(AvaloniaPropertyChangedEventArgs e, Control target)
    {
        if (e.Property == IsVisibleProperty && e.NewValue is true)
            Dispatcher.UIThread.Post(() => target.Focus());
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var compact = e.NewSize.Width < CompactWidth;
        Split.DisplayMode = compact ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        ZoomLabel.IsVisible = !compact;
        // Beside the document where there is room for both, on top of it on a phone.
        Grid.SetColumn(SignaturePanel, compact ? 0 : 1);
        SignaturePanel.Width = compact ? double.NaN : 340;
        _compact = compact;
        if (!UsesMenuSheet) CloseMenuSheet();
    }

    // ------------------------------------------------------ open, save, print, share

    // ------------------------------------------------------------------------ menu

    private bool _compact;

    /// <summary>Phones get the menu as a bottom sheet, wide windows as a drop-down list.</summary>
    private bool UsesMenuSheet => _compact || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();

    private void OnMenuClick(object? sender, RoutedEventArgs e)
    {
        if (!UsesMenuSheet)
        {
            Avalonia.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(MenuButton);
            return;
        }

        // Start below the edge and let the transition slide it up.
        SheetCard.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(320px)");
        MenuSheet.IsVisible = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => SheetCard.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(0px)"),
            Avalonia.Threading.DispatcherPriority.Background);
    }

    private void CloseMenuSheet() => MenuSheet.IsVisible = false;

    private void OnSheetScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        CloseMenuSheet();
        e.Handled = true;
    }

    /// <summary>Android's back gesture closes the sheet instead of leaving the app.</summary>
    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (!MenuSheet.IsVisible) return;
        CloseMenuSheet();
        e.Handled = true;
    }

    // Any choice made in the sheet closes it.
    private void OnSheetItemClick(object? sender, RoutedEventArgs e) => CloseMenuSheet();

    private async void OnOpenClick(object? sender, RoutedEventArgs e) => await PickAndOpenAsync();

    private async void OnSaveAsClick(object? sender, RoutedEventArgs e) => await PickAndSaveAsync();

    private async void OnPrintClick(object? sender, RoutedEventArgs e)
    {
        await CloseFieldEditorAsync(commit: true);
        if (ViewModel is { } viewModel && TopLevel.GetTopLevel(this) is { } topLevel)
            await viewModel.PrintAsync(topLevel);
    }

    private async void OnShareClick(object? sender, RoutedEventArgs e)
    {
        await CloseFieldEditorAsync(commit: true);
        if (ViewModel is { } viewModel && TopLevel.GetTopLevel(this) is { } topLevel)
            await viewModel.ShareAsync(topLevel);
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e) => await CopySelectionAsync();

    private void OnSelectAllClick(object? sender, RoutedEventArgs e) => View.SelectAll();

    private async void OnCloseDocumentClick(object? sender, RoutedEventArgs e) => await CloseDocumentAsync();

    private async Task CloseDocumentAsync()
    {
        if (await ConfirmLoseChangesAsync()) ViewModel?.CloseDocumentCommand.Execute(null);
    }

    private async void OnExitClick(object? sender, RoutedEventArgs e)
    {
        // On the desktop, closing the window ends the app; the window itself asks about unsaved changes.
        if (TopLevel.GetTopLevel(this) is Window window)
            window.Close();
        else if (await ConfirmLoseChangesAsync())
            App.Platform?.Exit();
    }

    private async void OnSelectionCopyClick(object? sender, RoutedEventArgs e)
    {
        // As on Android in general: copying ends the selection.
        await CopySelectionAsync();
        View.ClearSelection();
    }

    private void OnSelectionClearClick(object? sender, RoutedEventArgs e) => View.ClearSelection();

    private async Task CopySelectionAsync()
    {
        try
        {
            await View.CopySelectionAsync();
        }
        catch (Exception ex)
        {
            if (ViewModel is { } viewModel) viewModel.ErrorMessage = $"Kopieren fehlgeschlagen: {ex.Message}";
        }
    }

    private async Task PickAndOpenAsync()
    {
        if (ViewModel is not { } viewModel || TopLevel.GetTopLevel(this) is not { } topLevel) return;
        await CloseFieldEditorAsync(commit: true);

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Dokument öffnen",
            AllowMultiple = false,
            FileTypeFilter = [s_documents, s_pdfFiles, s_docxFiles, FilePickerFileTypes.All],
        });
        if (files.Count != 1) return;

        var file = files[0];
        await viewModel.OpenAsync(() => file.OpenReadAsync(), file.Name);
        View.Focus();
    }

    private async Task PickAndSaveAsync()
    {
        if (ViewModel is not { HasDocument: true } viewModel || TopLevel.GetTopLevel(this) is not { } topLevel) return;
        await CloseFieldEditorAsync(commit: true);

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Speichern unter",
            SuggestedFileName = viewModel.FileName,
            DefaultExtension = viewModel.FileExtension,
            FileTypeChoices = [viewModel.FileExtension == "docx" ? s_docxFiles : s_pdfFiles],
        });
        if (file is not null) await viewModel.SaveAsync(() => file.OpenWriteAsync());
    }

    // ------------------------------------------------------------------ form fields

    private async void OnFormFieldActivated(object? sender, FormFieldEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        await CloseFieldEditorAsync(commit: true);

        var field = e.Field;
        switch (field.Kind)
        {
            case FormFieldKind.CheckBox or FormFieldKind.RadioButton:
                await viewModel.EditFormAsync(document => document.ToggleFormField(field));
                break;

            case FormFieldKind.Text:
                var bounds = View.GetFieldBounds(field);
                var textBox = new TextBox
                {
                    Text = field.Value,
                    AcceptsReturn = field.IsMultiline,
                    TextWrapping = field.IsMultiline ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap,
                    PasswordChar = field.IsPassword ? '•' : default,
                    FontSize = field.IsMultiline ? 13 : Math.Clamp(bounds.Height * 0.6, 9, 28),
                    Padding = new Thickness(3, 0),
                    MinHeight = 0,
                    MinWidth = 0,
                    CornerRadius = default,
                    VerticalContentAlignment = field.IsMultiline
                        ? Avalonia.Layout.VerticalAlignment.Top
                        : Avalonia.Layout.VerticalAlignment.Center,
                };
                textBox.KeyDown += OnFieldEditorKeyDown;
                textBox.LostFocus += (_, _) => _ = CloseFieldEditorAsync(commit: true);
                ShowFieldEditor(textBox, field, bounds);
                textBox.SelectAll();
                break;

            case FormFieldKind.Choice:
                var comboBox = new ComboBox
                {
                    ItemsSource = field.Options,
                    SelectedIndex = field.SelectedOption,
                    Padding = new Thickness(3, 0),
                    MinHeight = 0,
                    MinWidth = 0,
                    CornerRadius = default,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                };
                comboBox.SelectionChanged += (_, _) => _ = CloseFieldEditorAsync(commit: true);
                comboBox.DropDownClosed += (_, _) => _ = CloseFieldEditorAsync(commit: true);
                comboBox.KeyDown += OnFieldEditorKeyDown;
                ShowFieldEditor(comboBox, field, View.GetFieldBounds(field));
                comboBox.IsDropDownOpen = true;
                break;
        }
    }

    private void ShowFieldEditor(Control editor, FormField field, Rect bounds)
    {
        PlaceFieldEditor(editor, bounds);
        _fieldEditor = editor;
        _editedField = field;
        FieldEditorLayer.Children.Add(editor);
        editor.Focus();
    }

    private void PlaceFieldEditor(Control editor, Rect bounds)
    {
        var origin = View.TranslatePoint(bounds.TopLeft, FieldEditorLayer) ?? bounds.TopLeft;
        Canvas.SetLeft(editor, origin.X);
        Canvas.SetTop(editor, origin.Y);
        editor.Width = Math.Max(bounds.Width, 24);
        editor.Height = Math.Max(bounds.Height, 16);
    }

    private async void OnFieldEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            await CloseFieldEditorAsync(commit: false);
            View.Focus();
        }
        else if (e.Key == Key.Enter && sender is TextBox { AcceptsReturn: false })
        {
            e.Handled = true;
            await CloseFieldEditorAsync(commit: true);
            View.Focus();
        }
    }

    private async Task CloseFieldEditorAsync(bool commit)
    {
        if (_fieldEditor is not { } editor || _editedField is not { } field) return;

        // Clear first: removing the editor makes it lose focus, which calls back into here.
        _fieldEditor = null;
        _editedField = null;
        FieldEditorLayer.Children.Remove(editor);

        if (!commit || ViewModel is not { } viewModel) return;
        switch (editor)
        {
            case TextBox textBox when (textBox.Text ?? "") != field.Value:
                var text = textBox.Text ?? "";
                await viewModel.EditFormAsync(document => document.SetFormFieldText(field, text));
                break;
            case ComboBox comboBox when comboBox.SelectedIndex >= 0 && comboBox.SelectedIndex != field.SelectedOption:
                var index = comboBox.SelectedIndex;
                await viewModel.EditFormAsync(document => document.SelectFormFieldOption(field, index));
                break;
        }
    }

    // --------------------------------------------------------------------- keyboard

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || ViewModel is not { } viewModel) return;

        var control = e.KeyModifiers == KeyModifiers.Control;
        var plain = e.KeyModifiers == KeyModifiers.None;
        e.Handled = true;

        if (plain && e.Key == Key.Escape && MenuSheet.IsVisible)
            CloseMenuSheet();
        else if (plain && e.Key == Key.Escape && _unsavedChoice is not null)
            _unsavedChoice.TrySetResult("cancel");
        else if (plain && e.Key == Key.Escape && viewModel.IsPropertiesOpen)
            viewModel.ClosePropertiesCommand.Execute(null);
        else if (plain && e.Key == Key.Escape && viewModel.IsSignaturesOpen)
            viewModel.IsSignaturesOpen = false;
        else if (plain && e.Key == Key.Escape && viewModel.IsPdfDefaultOpen)
            viewModel.IsPdfDefaultOpen = false;
        else if (plain && e.Key == Key.Escape && viewModel.IsAboutOpen)
            viewModel.IsAboutOpen = false;
        else if (control && e.Key == Key.O)
            await PickAndOpenAsync();
        else if (plain && e.Key == Key.F9)
            viewModel.ToggleSidebarCommand.Execute(null);
        else if (!viewModel.HasDocument)
            e.Handled = false;
        else if (control && e.Key == Key.W)
            await CloseDocumentAsync();
        else if (control && e.Key == Key.S)
            await PickAndSaveAsync();
        else if (control && e.Key == Key.P && viewModel.CanPrint)
            OnPrintClick(this, e);
        else if (control && e.Key == Key.C)
            await CopySelectionAsync();
        else if (control && e.Key == Key.A)
            View.SelectAll();
        else if (control && e.Key == Key.F)
        {
            viewModel.IsFindOpen = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (plain && e.Key == Key.Escape && viewModel.IsFindOpen)
        {
            viewModel.CloseFindCommand.Execute(null);
            View.Focus();
        }
        else if (e.Key == Key.F3 && plain || control && e.Key == Key.G)
            viewModel.FindNextCommand.Execute(null);
        else if (e.Key == Key.F3 && e.KeyModifiers == KeyModifiers.Shift)
            viewModel.FindPreviousCommand.Execute(null);
        else if (control && e.Key is Key.OemPlus or Key.Add)
            viewModel.ZoomInCommand.Execute(null);
        else if (control && e.Key is Key.OemMinus or Key.Subtract)
            viewModel.ZoomOutCommand.Execute(null);
        else if (control && e.Key is Key.D0 or Key.NumPad0)
            viewModel.ZoomOriginalCommand.Execute(null);
        else if (control && e.Key == Key.Left)
            viewModel.RotateLeftCommand.Execute(null);
        else if (control && e.Key == Key.Right)
            viewModel.RotateRightCommand.Execute(null);
        else
            e.Handled = false;
    }
}
