using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class ZapretView : UserControl
{
    private ZapretViewModel? _viewModel;
    private string? _currentSubTabKey;
    private int _subTabGeneration;
    private bool? _stackedHero;

    public ZapretView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachViewModel();
        SizeChanged += (_, _) => UpdateHeroLayout();
        Loaded += (_, _) =>
        {
            AttachViewModel();
            UpdateHeroLayout();
            _viewModel?.Settings?.EnsureReleasesLoaded();
            ApplySelection();
            UpdateSubTabContent(animate: false);
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (ControlPane is not null)
                    {
                        SmoothScrollService.Cancel(ControlPane);
                        ControlPane.ScrollToVerticalOffset(0);
                    }
                }),
                DispatcherPriority.ContextIdle);
        };
        Unloaded += (_, _) =>
        {
            StopSubTabAnimations();
            _subTabGeneration++;
            _currentSubTabKey = null;

            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
                _viewModel = null;
            }
        };
    }

    private ZapretViewModel? ViewModel => DataContext as ZapretViewModel;

    private void UpdateHeroLayout()
    {
        if (ZapretHeroGrid is null || ZapretHeroActionColumn is null
            || ZapretHeroActionRow is null || ZapretHeroActions is null)
        {
            return;
        }

        var stacked = ActualWidth > 0 && ActualWidth < 760;
        if (_stackedHero == stacked)
        {
            return;
        }

        _stackedHero = stacked;
        if (stacked)
        {
            ZapretHeroActionColumn.Width = new GridLength(0);
            ZapretHeroActionRow.Height = GridLength.Auto;
            Grid.SetColumn(ZapretHeroActions, 0);
            Grid.SetRow(ZapretHeroActions, 1);
            Grid.SetColumnSpan(ZapretHeroActions, 3);
            ZapretHeroActions.MinWidth = 0;
            ZapretHeroActions.Margin = new Thickness(0, 12, 0, 0);
            ZapretHeroActions.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            ZapretHeroActionColumn.Width = GridLength.Auto;
            ZapretHeroActionRow.Height = new GridLength(0);
            Grid.SetColumn(ZapretHeroActions, 2);
            Grid.SetRow(ZapretHeroActions, 0);
            Grid.SetColumnSpan(ZapretHeroActions, 1);
            ZapretHeroActions.MinWidth = 232;
            ZapretHeroActions.Margin = new Thickness(18, 0, 0, 0);
            ZapretHeroActions.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
    }

    private void AttachViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        }

        _viewModel = DataContext as ZapretViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            _viewModel.Settings?.EnsureReleasesLoaded();
            Dispatcher.BeginInvoke(new Action(ApplySelection), DispatcherPriority.Background);
            Dispatcher.BeginInvoke(
                new Action(() => UpdateSubTabContent(animate: false)),
                DispatcherPriority.Background);
        }
    }

    private void SubTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || SubTabsListBox.SelectedItem is not SubTabItem item)
        {
            return;
        }

        UpdateSubTabContent(item.Key, animate: true);
    }

    private void UpdateSubTabContent(bool animate)
    {
        if (ControlPane is null || AddressesPane is null)
        {
            return;
        }

        var key = (SubTabsListBox.SelectedItem as SubTabItem)?.Key
                  ?? _viewModel?.SelectedSubTab?.Key
                  ?? "control";
        UpdateSubTabContent(key, animate);
    }

    private void UpdateSubTabContent(string key, bool animate)
    {
        if (ControlPane is null || TestPane is null || SettingsPane is null || AddressesPane is null)
        {
            return;
        }

        if (_currentSubTabKey is not null
            && string.Equals(_currentSubTabKey, key, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var oldKey = _currentSubTabKey;
        _currentSubTabKey = key;
        if (Window.GetWindow(this) is Zoc.App.MainWindow mainWindow)
        {
            mainWindow.ResetWheelTarget();
        }

        var newPane = PaneFor(key);
        var oldPane = PaneFor(oldKey) ?? PaneList.FirstOrDefault(pane =>
            pane is not null
            && pane.Visibility == Visibility.Visible
            && !ReferenceEquals(pane, newPane));

        if (oldPane is null || ReferenceEquals(oldPane, newPane))
        {
            foreach (var pane in PaneList)
            {
                if (pane is not null)
                {
                    SetPane(pane, ReferenceEquals(pane, newPane));
                }
            }

            return;
        }

        EnsureRenderTransform(newPane);
        EnsureRenderTransform(oldPane);

        if (!animate || oldKey is null || !SystemParameters.ClientAreaAnimation)
        {
            _subTabGeneration++;
            SetPane(newPane, visible: true);
            foreach (var pane in PaneList)
            {
                if (pane is not null && !ReferenceEquals(pane, newPane))
                {
                    SetPane(pane, visible: false);
                }
            }

            SmoothScrollService.Cancel(newPane);
            newPane.ScrollToVerticalOffset(0);
            return;
        }

        var oldIndex = IndexOfSubTab(oldKey);
        var newIndex = IndexOfSubTab(key);
        var direction = newIndex >= oldIndex ? 1 : -1;
        const double offset = 46;
        var generation = ++_subTabGeneration;

        StopPaneAnimations(newPane);
        StopPaneAnimations(oldPane);

        var newTransform = (TranslateTransform)newPane.RenderTransform;
        var oldTransform = (TranslateTransform)oldPane.RenderTransform;

        newPane.Visibility = Visibility.Visible;
        oldPane.Visibility = Visibility.Visible;
        SmoothScrollService.Cancel(newPane);
        newPane.ScrollToVerticalOffset(0);
        newPane.Opacity = 1;
        newTransform.X = 0;
        oldPane.Opacity = 0;
        oldTransform.X = -direction * offset;

        Panel.SetZIndex(newPane, 1);
        Panel.SetZIndex(oldPane, 0);

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(220);

        var newOpacity = new DoubleAnimation(0, 1, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        var newSlide = new DoubleAnimation(direction * offset, 0, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        var oldOpacity = new DoubleAnimation(1, 0, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        var oldSlide = new DoubleAnimation(0, -direction * offset, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };

        newSlide.Completed += (_, _) =>
        {
            if (generation != _subTabGeneration)
            {
                return;
            }

            StopSubTabAnimations();
            foreach (var pane in PaneList)
            {
                if (pane is not null)
                {
                    SetPane(pane, ReferenceEquals(pane, newPane));
                }
            }

            if (Window.GetWindow(this) is Zoc.App.MainWindow mainWindow)
            {
                mainWindow.ResetWheelTarget();
            }
        };

        newPane.BeginAnimation(OpacityProperty, newOpacity);
        newTransform.BeginAnimation(TranslateTransform.XProperty, newSlide);
        oldPane.BeginAnimation(OpacityProperty, oldOpacity);
        oldTransform.BeginAnimation(TranslateTransform.XProperty, oldSlide);
    }

    private int IndexOfSubTab(string? key)
    {
        var tabs = _viewModel?.SubTabs;
        if (tabs is null || key is null)
        {
            return -1;
        }

        for (var i = 0; i < tabs.Count; i++)
        {
            if (string.Equals(tabs[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static void EnsureRenderTransform(ScrollViewer pane)
    {
        if (pane.RenderTransform is not TranslateTransform)
        {
            pane.RenderTransform = new TranslateTransform();
        }
    }

    private static void SetPane(ScrollViewer pane, bool visible)
    {
        StopPaneAnimations(pane);
        pane.Opacity = visible ? 1 : 0;
        if (pane.RenderTransform is TranslateTransform transform)
        {
            transform.X = 0;
        }

        pane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StopSubTabAnimations()
    {
        foreach (var pane in PaneList)
        {
            if (pane is not null)
            {
                StopPaneAnimations(pane);
            }
        }
    }

    private ScrollViewer?[] PaneList => [ControlPane, TestPane, SettingsPane, AddressesPane];

    private ScrollViewer PaneFor(string? key) => key switch
    {
        "addresses" => AddressesPane,
        "test" => TestPane,
        "settings" => SettingsPane,
        _ => ControlPane,
    };

    private static void StopPaneAnimations(ScrollViewer pane)
    {
        pane.BeginAnimation(OpacityProperty, null);
        if (pane.RenderTransform is TranslateTransform transform)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ZapretViewModel.SelectedStrategy))
        {
            Dispatcher.BeginInvoke(new Action(ApplySelection), DispatcherPriority.Background);
        }
    }

    private void ApplySelection()
    {
        var selected = _viewModel?.SelectedStrategy;
        if (selected is null || StrategyListBox.Items.Count == 0)
        {
            return;
        }

        if (!ReferenceEquals(StrategyListBox.SelectedItem, selected))
        {
            StrategyListBox.SelectedItem = selected;
        }
    }

    private void OpenStrategyTest_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        if (viewModel.Strategies.Count == 0)
        {
            MessageBox.Show(
                "Стратегии не найдены. Проверьте папку Zapret в разделе Zapret → «Управление».",
                "Проверка стратегий",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var window = new StrategyTestWindow(viewModel)
        {
            Owner = Window.GetWindow(this) ?? Application.Current.MainWindow,
        };
        window.ShowDialog();
    }

    private void GameFilter_Click(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private void Ipset_Click(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private void TargetPreset_Click(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private static void OpenMenu(object sender)
    {
        if (sender is Button { ContextMenu: not null } button)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }
    }

    private void GameFilterItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string mode })
        {
            ViewModel?.GameFilterCommand.Execute(mode);
        }
    }

    private void IpsetItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string mode })
        {
            ViewModel?.IpsetCommand.Execute(mode);
        }
    }

    private void TargetPresetItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string index } && int.TryParse(index, out var position)
            && position >= 0 && position < ZapretViewModel.TargetPresets.Length)
        {
            if (ViewModel is { } viewModel)
            {
                viewModel.TargetPreset = ZapretViewModel.TargetPresets[position];
            }
        }
    }

    private void AddService_Click(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private void AddressServiceItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string service })
        {
            ViewModel?.AddServiceCommand.Execute(service);
        }
    }

    private void ExpertActions_Click(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private void ExpertShowCommand_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.ShowStrategyCommand.Execute(null);

    private void ExpertStartStandalone_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.StartStandaloneCommand.Execute(null);

    private void ExpertStopWinws_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.StopWinwsCommand.Execute(null);

    private void OpenTestTab_Click(object sender, RoutedEventArgs e) => SelectTab("test");

    private void OpenSettingsTab_Click(object sender, RoutedEventArgs e) => SelectTab("settings");

    private void OpenAddressesTab_Click(object sender, RoutedEventArgs e) => SelectTab("addresses");

    private void SelectTab(string key)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.SelectedSubTab = _viewModel.SubTabs.FirstOrDefault(item => item.Key == key)
                                    ?? _viewModel.SelectedSubTab;
    }
}
