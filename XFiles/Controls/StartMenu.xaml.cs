using System;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace XFiles.Controls
{
    public enum StartMenuItem
    {
        Settings,
        About,
        ViewLogs,
        CloseApplication,
        Search,
        JumpToLetter,
        SearchFiles,
        ControlsGuide
    }

    public class MenuItem
    {
        public StartMenuItem Item { get; set; }
        public string Label { get; set; }
        public string IconPath { get; set; }
        public Visibility ChevronVisibility =>
            Item == StartMenuItem.Search || Item == StartMenuItem.Settings
                ? Visibility.Visible : Visibility.Collapsed;

        public override string ToString() => Label;
    }

    public sealed partial class StartMenu : UserControl
    {
        private TaskCompletionSource<StartMenuItem?> _tcs;
        private bool _inSubMenu;
        public Action OnClosed;

        private const string IconBase = "ms-appx:///Assets/Views/StartMenu/";

        private static readonly MenuItem[] MainItems =
        {
            new MenuItem { Item = StartMenuItem.Search, Label = "Search", IconPath = IconBase + "startmenu-search-48.png" },
            new MenuItem { Item = StartMenuItem.Settings, Label = "Settings", IconPath = IconBase + "startmenu-settings-48.png" },
            new MenuItem { Item = StartMenuItem.ControlsGuide, Label = "Controls guide", IconPath = IconBase + "startmenu-guide-48.png" },
            new MenuItem { Item = StartMenuItem.ViewLogs, Label = "View logs", IconPath = IconBase + "startmenu-logs-48.png" },
            new MenuItem { Item = StartMenuItem.About, Label = "About", IconPath = IconBase + "startmenu-about-48.png" },
            new MenuItem { Item = StartMenuItem.CloseApplication, Label = "Exit app", IconPath = IconBase + "startmenu-close-48.png" }
        };

        private static readonly MenuItem[] SearchItems =
        {
            new MenuItem { Item = StartMenuItem.JumpToLetter, Label = "Jump to letter", IconPath = IconBase + "startmenu-search-48.png" },
            new MenuItem { Item = StartMenuItem.SearchFiles, Label = "Search files", IconPath = IconBase + "startmenu-search-48.png" }
        };

        public bool IsOpen => Visibility == Visibility.Visible;

        public StartMenu()
        {
            InitializeComponent();
        }

        public Task<StartMenuItem?> ShowAsync()
        {
            _tcs = new TaskCompletionSource<StartMenuItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Visibility = Visibility.Visible;
            UiTransitions.OverlayPopIn(this, 200);
            ShowMenu(false);
            return _tcs.Task;
        }

        private void ShowMenu(bool search)
        {
            _inSubMenu = search;
            MenuTitleText.Text = search ? "Search" : "Quick menu";
            MenuList.ItemsSource = search ? SearchItems : MainItems;
            SelectIndex(0);
            MenuList.Focus(FocusState.Programmatic);
        }

        private void SelectIndex(int index)
        {
            MenuList.SelectedIndex = index;
            MenuList.ScrollIntoView(MenuList.SelectedItem);
        }

        public void ForwardDPad(VirtualKey key)
        {
            if (!IsOpen) return;
            switch (key)
            {
                case VirtualKey.Up:
                    SelectIndex(Math.Max(0, MenuList.SelectedIndex - 1));
                    break;
                case VirtualKey.Down:
                    SelectIndex(Math.Min(MenuList.Items.Count - 1, MenuList.SelectedIndex + 1));
                    break;
                case VirtualKey.GamepadA:
                case VirtualKey.Enter:
                    if (MenuList.SelectedItem is MenuItem item)
                        Activate(item);
                    break;
                case VirtualKey.GamepadB:
                case VirtualKey.Escape:
                    if (_inSubMenu)
                        ShowMenu(false);
                    else
                        Close(null);
                    break;
            }
        }

        private void OnMenuKeyDown(object sender, KeyRoutedEventArgs e)
        {
            switch (e.Key)
            {
                case VirtualKey.Up:
                case VirtualKey.Down:
                case VirtualKey.Enter:
                case VirtualKey.Escape:
                    e.Handled = true;
                    ForwardDPad(e.Key);
                    break;
                case VirtualKey.GamepadA:
                    // Gamepad buttons are dispatched by the input router.
                    e.Handled = true;
                    break;
            }
        }

        private void OnMenuItemClick(object sender, ItemClickEventArgs e)
        {
            if (IsOpen && e.ClickedItem is MenuItem item)
                Activate(item);
        }

        private void Activate(MenuItem item)
        {
            if (item.Item == StartMenuItem.Search)
            {
                Log.Dbg("StartMenu: opened Search submenu");
                ShowMenu(true);
            }
            else
            {
                Close(item.Item);
            }
        }

        private void OnBackdropTapped(object sender, TappedRoutedEventArgs e) => Close(null);

        private void Close(StartMenuItem? result)
        {
            Log.Dbg("StartMenu: closing with selection {Selection}", result);
            Visibility = Visibility.Collapsed;
            _tcs?.TrySetResult(result);
            OnClosed?.Invoke();
        }
    }
}
