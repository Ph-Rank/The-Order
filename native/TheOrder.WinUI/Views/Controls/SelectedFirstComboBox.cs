using System.Collections;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Windows.System;

namespace TheOrder.WinUI.Views;

[ContentProperty(Name = nameof(Options))]
public sealed class SelectedFirstComboBox : ContentControl
{
    public static readonly DependencyProperty OptionsSourceProperty = DependencyProperty.Register(
        nameof(OptionsSource), typeof(object), typeof(SelectedFirstComboBox),
        new PropertyMetadata(null, (target, _) => ((SelectedFirstComboBox)target).ChangeSource()));
    public static readonly DependencyProperty OptionIndexProperty = DependencyProperty.Register(
        nameof(OptionIndex), typeof(int), typeof(SelectedFirstComboBox),
        new PropertyMetadata(-1, (target, _) => ((SelectedFirstComboBox)target).ChangeSelection()));
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(object), typeof(SelectedFirstComboBox),
        new PropertyMetadata(null, (target, _) => ((SelectedFirstComboBox)target).UpdateHeader()));
    public static readonly DependencyProperty PlaceholderTextProperty = DependencyProperty.Register(
        nameof(PlaceholderText), typeof(string), typeof(SelectedFirstComboBox),
        new PropertyMetadata("", (target, _) => ((SelectedFirstComboBox)target).UpdateCaption()));

    internal static int FindOption<T>(ImmutableArray<T> options, Predicate<T> match)
    {
        for (int i = 0; i < options.Length; i++)
            if (match(options[i])) return i;
        return -1;
    }

    public ObservableCollection<object> Options { get; } = [];
    public object? OptionsSource
    {
        get => GetValue(OptionsSourceProperty);
        set => SetValue(OptionsSourceProperty, value);
    }

    public int OptionIndex
    {
        get => (int)GetValue(OptionIndexProperty);
        set => SetValue(OptionIndexProperty, value);
    }

    public object? Header
    {
        get => GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public string PlaceholderText
    {
        get => (string)GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public bool IsDropDownOpen => flyout.IsOpen;

    public object? SelectedOption
    {
        get => (uint)OptionIndex < (uint)master.Count ? master[OptionIndex] : null;
        set => OptionIndex = value is null ? -1 : IndexOf(value);
    }

    public event SelectionChangedEventHandler? OptionChanged;
    public event EventHandler? DropDownOpened;
    internal IReadOnlyList<object> PrimaryOptions => master;
    internal DropDownButton Trigger { get; }

    private readonly ContentPresenter header = new() { Margin = new(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    private readonly TextBlock caption = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Flyout flyout;
    private IReadOnlyList<object> master;
    private INotifyCollectionChanged? observedSource;
    private object? lastOption;
    private int lastIndex = -1;
    private bool synchronizing;

    public SelectedFirstComboBox()
    {
        master = Options;
        DefaultStyleKey = typeof(ContentControl);
        HorizontalAlignment = HorizontalAlignment.Left;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        IsTabStop = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);

        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        Trigger = new DropDownButton
        {
            Content = caption,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)resources["OrderDropDownTriggerStyle"]
        };
        flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShouldConstrainToRootBounds = true,
            FlyoutPresenterStyle = (Style)resources["OrderDropDownListStyle"]
        };
        Trigger.Flyout = flyout;
        Content = new StackPanel { Children = { header, Trigger } };

        Options.CollectionChanged += (_, args) =>
        {
            if (OptionsSource is null) RefreshOptions(args);
        };
        Loaded += (_, _) => ChangeSource();
        Unloaded += (_, _) =>
        {
            flyout.Hide();
            StopObservingSource();
        };
        Trigger.PreviewKeyDown += OnClosedKeyDown;
        Trigger.SizeChanged += (_, _) =>
        {
            if (flyout.IsOpen) flyout.Hide();
        };
        flyout.Opening += OnOpening;
        flyout.Closed += (_, _) =>
        {
            // Each opening gets a freshly ordered list. Release the previous rows, including account labels.
            if (!flyout.IsOpen && flyout.Content is ListView list) list.ItemsSource = null;
        };
        flyout.Opened += (_, _) =>
        {
            if (flyout.Content is ListView { SelectedItem: { } selection } list)
                list.ScrollIntoView(selection, ScrollIntoViewAlignment.Leading);
            DropDownOpened?.Invoke(this, EventArgs.Empty);
        };
        RegisterPropertyChangedCallback(AutomationProperties.AutomationIdProperty, (_, _) => SyncAccessibility());
        RegisterPropertyChangedCallback(AutomationProperties.NameProperty, (_, _) => SyncAccessibility());
    }

    private ListView CreateMenu()
    {
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var list = new ListView
        {
            IsItemClickEnabled = true,
            SingleSelectionFollowsFocus = false,
            SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = (DataTemplate)resources["OrderDropDownItemTemplate"],
            ItemContainerStyle = (Style)resources["OrderDropDownItemStyle"]
        };
        ScrollViewer.SetHorizontalScrollMode(list, ScrollMode.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        ScrollViewer.SetIsVerticalScrollChainingEnabled(list, false);
        list.ContainerContentChanging += (_, args) =>
        {
            if (args.Item is DropDownOption option)
                args.ItemContainer.IsEnabled = IsOptionEnabled(option.Index);
        };
        list.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is not DropDownOption option || !IsOptionEnabled(option.Index)) return;
            flyout.Hide();
            OptionIndex = option.Index;
        };
        flyout.Content = list;
        SyncAccessibility();
        return list;
    }

    private void OnOpening(object? sender, object args)
    {
        if (Trigger.XamlRoot is not { } root) return;
        var list = flyout.Content as ListView ?? CreateMenu();
        var bounds = Trigger.TransformToVisual(root.Content)
            .TransformBounds(new(0, 0, Trigger.ActualWidth, Trigger.ActualHeight));
        // The presenter adds a 1-DIP border and 4 DIPs of padding on each side.
        list.Width = Math.Max(0, bounds.Width - 10);
        double roomBelow = root.Size.Height - bounds.Bottom - 24;
        // Keep at least one usable row. The native flyout can flip in the last row of a short viewport.
        list.MaxHeight = Math.Clamp(roomBelow < 34 ? bounds.Top - 24 : roomBelow, 34, 320);
        PopulateRows(list);
    }

    private void ChangeSource()
    {
        StopObservingSource();
        if (IsLoaded && OptionsSource is INotifyCollectionChanged source)
        {
            observedSource = source;
            source.CollectionChanged += OnSourceItemsChanged;
        }
        RefreshOptions();
    }

    private void StopObservingSource()
    {
        if (observedSource is not null) observedSource.CollectionChanged -= OnSourceItemsChanged;
        observedSource = null;
    }

    private void OnSourceItemsChanged(object? sender, NotifyCollectionChangedEventArgs args) => RefreshOptions(args);

    private int IndexOf(object value)
    {
        for (int i = 0; i < master.Count; i++)
            if (Equals(master[i], value)) return i;
        return -1;
    }

    private void RefreshOptions(NotifyCollectionChangedEventArgs? change = null)
    {
        // Keep source indices authoritative even while the menu is showing
        // the selected row first. Only non-indexed sequences need materializing.
        master = OptionsSource switch
        {
            IReadOnlyList<object> source => source,
            IEnumerable sequence => sequence.Cast<object>().ToArray(),
            _ => Options
        };
        if (lastOption is not null && !Equals(lastOption, SelectedOption))
        {
            synchronizing = true;
            try
            {
                OptionIndex = IndexOf(lastOption);
            }
            finally
            {
                synchronizing = false;
            }
        }
        if (flyout.IsOpen && flyout.Content is ListView list)
        {
            // Appending guide sources must not disturb the scroll position.
            if (change is { Action: NotifyCollectionChangedAction.Add } &&
                list.ItemsSource is ObservableCollection<DropDownOption> rows && change.NewStartingIndex == rows.Count)
                while (rows.Count < master.Count) rows.Add(CreateRow(rows.Count));
            else PopulateRows(list);
        }
        ChangeSelection();
    }

    private void PopulateRows(ListView list)
    {
        var rows = new ObservableCollection<DropDownOption>(Enumerable.Range(0, master.Count)
            .Select(CreateRow).ToArray());
        if (SelectedOption is not null && OptionIndex > 0) rows.Move(OptionIndex, 0);
        list.ItemsSource = rows;
        list.SelectedIndex = SelectedOption is null ? -1 : 0;
    }

    private DropDownOption CreateRow(int index)
    {
        var item = master[index];
        var label = Display(item);
        var tooltip = item is ComboBoxItem option ? ToolTipService.GetToolTip(option) : null;
        return new(index, label, tooltip ?? label);
    }

    private void UpdateHeader()
    {
        header.Content = Header;
        header.Visibility = Header is null or "" ? Visibility.Collapsed : Visibility.Visible;
        SyncAccessibility();
    }

    private void UpdateCaption()
    {
        caption.Text = SelectedOption is { } item ? Display(item) : PlaceholderText;
        SyncAccessibility();
    }

    private void SyncAccessibility()
    {
        var id = AutomationProperties.GetAutomationId(this);
        AutomationProperties.SetAutomationId(Trigger, id);
        if (flyout.Content is ListView list)
            AutomationProperties.SetAutomationId(list, string.IsNullOrEmpty(id) ? "" : id + "Choices");
        var name = AutomationProperties.GetName(this);
        AutomationProperties.SetName(Trigger, string.IsNullOrEmpty(name) ? Header as string ?? caption.Text : name);
        AutomationProperties.SetItemStatus(Trigger, caption.Text);
    }

    private static string Display(object item)
        => (item is ComboBoxItem option ? option.Content : item)?.ToString() ?? "";

    private void ChangeSelection()
    {
        if (synchronizing) return;
        UpdateCaption();
        var selected = SelectedOption;
        var index = selected is null ? -1 : OptionIndex;
        if (flyout.IsOpen && flyout.Content is ListView { ItemsSource: ObservableCollection<DropDownOption> rows } list)
            list.SelectedItem = rows.FirstOrDefault(row => row.Index == index);
        if (index == lastIndex && Equals(selected, lastOption)) return;
        var previous = lastOption;
        lastOption = selected;
        lastIndex = index;
        OptionChanged?.Invoke(this, new(previous is null ? [] : [previous], selected is null ? [] : [selected]));
    }

    private void OnClosedKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (flyout.IsOpen || args.Key is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End))
            return;
        if (Keyboard.IsDown(VirtualKey.Menu))
        {
            if (args.Key != VirtualKey.Down) return;
            args.Handled = true;
            flyout.ShowAt(Trigger);
            return;
        }

        var index = OptionIndex;
        switch (args.Key)
        {
            case VirtualKey.Up:
                SelectFrom(index - 1, -1);
                break;
            case VirtualKey.Down:
                SelectFrom(index + 1, 1);
                break;
            case VirtualKey.Home:
                SelectFrom(0, 1);
                break;
            case VirtualKey.End:
                SelectFrom(master.Count - 1, -1);
                break;
        }
        args.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs args)
    {
        if (!flyout.IsOpen && Trigger.FocusState != FocusState.Unfocused && IsEnabled)
        {
            var delta = args.GetCurrentPoint(Trigger).Properties.MouseWheelDelta;
            if (delta != 0)
            {
                int step = -Math.Sign(delta);
                SelectFrom(OptionIndex + step, step);
                args.Handled = true;
                return;
            }
        }
        base.OnPointerWheelChanged(args);
    }

    private bool IsOptionEnabled(int index) =>
        (uint)index < (uint)master.Count && master[index] is not ComboBoxItem { IsEnabled: false };

    private void SelectFrom(int start, int step)
    {
        for (int index = start; (uint)index < (uint)master.Count; index += step)
        {
            if (!IsOptionEnabled(index)) continue;
            OptionIndex = index;
            return;
        }
    }

    internal sealed record DropDownOption(int Index, string Label, object Tooltip);
}
