using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ChatClient.ViewModels;
using System;
using System.Reactive.Linq;
using System.Threading.Tasks;

namespace ChatClient.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Set the parent window reference in the view model
        DataContextChanged += (s, e) =>
        {
            if (DataContext is MainWindowViewModel viewModel)
            {
                viewModel.SetParentWindow(this);
            }
        };

        // Add keyboard shortcuts
        KeyDown += OnWindowKeyDown;
    }



    private void OnUserItemTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border border &&
            border.DataContext is string username &&
            DataContext is MainWindowViewModel viewModel)
        {
           
            viewModel.SelectUserCommand.Execute(username);

           
            Dispatcher.UIThread.Post(() =>
            {
                if (this.FindControl<TextBox>("PrivateMessageTextBox") is TextBox privateMessageBox)
                {
                    privateMessageBox.Focus();
                }
            });
        }
    }

    private void OnUserItemClicked(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border border &&
            border.Tag is string username &&
            DataContext is MainWindowViewModel viewModel)
        {
            System.Diagnostics.Debug.WriteLine($"User clicked: {username}");
            Console.WriteLine($"User clicked: {username}");

            // Don't select yourself
            if (username == viewModel.Username)
            {
                viewModel.Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Cannot send private message to yourself");
                return;
            }

            viewModel.PrivateMessageTarget = username;

            viewModel.Messages.Add($"[{DateTime.Now:HH:mm:ss}] [SYSTEM] Selected {username} for private messaging");

            System.Diagnostics.Debug.WriteLine($"PrivateMessageTarget is now: '{viewModel.PrivateMessageTarget}'");
            Console.WriteLine($"PrivateMessageTarget is now: '{viewModel.PrivateMessageTarget}'");

            Task.Run(async () =>
            {
                await Task.Delay(100); 

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var privateMessageBox = this.FindControl<TextBox>("PrivateMessageTextBox");
                    if (privateMessageBox != null)
                    {
                        privateMessageBox.Focus();
                        privateMessageBox.SelectAll();
                        System.Diagnostics.Debug.WriteLine("Focused private message box");
                    }
                    else
                    {
                        System.Diagnostics.Debug.WriteLine("Could not find PrivateMessageBox control");
                        var altBox = this.FindControl<TextBox>("PrivateMessageInputTextBox");
                        if (altBox != null)
                        {
                            altBox.Focus();
                            altBox.SelectAll();
                            System.Diagnostics.Debug.WriteLine("Focused alternative private message box");
                        }
                    }
                });
            });
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        // Handle Enter key in message input (when focused)
        if (e.Key == Key.Enter && this.GetFocusedElement() is TextBox textBox)
        {
            // Check if it's the main message input
            if (textBox.Text == viewModel.CurrentMessage && !string.IsNullOrWhiteSpace(textBox.Text))
            {
                viewModel.SendMessageCommand.Execute().Subscribe();
                e.Handled = true;
            }
            // Check if it's the private message input
            else if (textBox.Text == viewModel.PrivateMessage && !string.IsNullOrWhiteSpace(textBox.Text))
            {
                viewModel.SendPrivateMessageCommand.Execute().Subscribe();
                e.Handled = true;
            }
        }

        // Handle Ctrl+L for clearing messages
        if (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            viewModel.ClearMessagesCommand.Execute().Subscribe();
            e.Handled = true;
        }

        // Handle F5 for connect/disconnect
        if (e.Key == Key.F5)
        {
            if (viewModel.IsConnected)
            {
                viewModel.DisconnectCommand.Execute().Subscribe();
            }
            else
            {
                viewModel.ConnectCommand.Execute().Subscribe();
            }
            e.Handled = true;
        }
    }

    private Control? GetFocusedElement()
    {
        return FocusManager?.GetFocusedElement() as Control;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        // Auto-scroll messages to bottom when new messages arrive
        if (this.FindControl<ScrollViewer>("MessagesScrollViewer") is ScrollViewer scrollViewer)
        {
            if (DataContext is MainWindowViewModel viewModel)
            {
                // Subscribe to collection changes to auto-scroll
                viewModel.Messages.CollectionChanged += (s, e) =>
                {
                    // Use dispatcher to ensure UI thread execution
                    Dispatcher.UIThread.Post(() =>
                    {
                        scrollViewer.ScrollToEnd();
                    });
                };
            }
        }

        // Set focus to username field if not connected
        if (DataContext is MainWindowViewModel vm && !vm.IsConnected)
        {
            // Find and focus the username textbox
            Dispatcher.UIThread.Post(() =>
            {
                if (this.FindControl<TextBox>("UsernameTextBox") is TextBox usernameBox)
                {
                    usernameBox.Focus();
                }
            });
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            // Trigger disconnect but don't wait for it
            if (viewModel.IsConnected)
            {
                viewModel.DisconnectCommand.Execute().Subscribe();
            }
            viewModel.Dispose();
        }

        base.OnClosing(e);
    }
}