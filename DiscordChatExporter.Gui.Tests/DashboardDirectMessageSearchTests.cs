using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Gui.Framework;
using DiscordChatExporter.Gui.Localization;
using DiscordChatExporter.Gui.Services;
using DiscordChatExporter.Gui.ViewModels;
using DiscordChatExporter.Gui.ViewModels.Components;
using DiscordChatExporter.Gui.ViewModels.Dialogs;
using DiscordChatExporter.Gui.Views.Components;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DiscordChatExporter.Gui.Tests;

// "Find DM by user ID": the search narrows the Direct Messages list to the matching DMs and selects
// them, clearing it restores the full list without dropping the selection, and Enter in the box
// must not reach the token box's default button (which would re-pull every server).
public sealed class DashboardDirectMessageSearchTests
{
    private static DashboardViewModel CreateViewModel()
    {
        var services = new ServiceCollection();
        services.AddSingleton<DialogManager>();
        services.AddSingleton<SnackbarManager>();
        services.AddSingleton<ViewManager>();
        services.AddSingleton<ViewModelManager>();
        services.AddSingleton(TestSettingsServiceFactory.Create());
        services.AddSingleton<UpdateService>();
        services.AddSingleton<LocalizationManager>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<LibraryViewModel>();
        services.AddTransient<ConversionViewModel>();
        services.AddTransient<ExportSetupViewModel>();
        services.AddTransient<MessageBoxViewModel>();
        services.AddTransient<SettingsViewModel>();

        return services.BuildServiceProvider(true).GetRequiredService<DashboardViewModel>();
    }

    private static Channel Dm(
        ulong id,
        string name,
        ChannelKind kind = ChannelKind.DirectTextChat
    ) =>
        new(
            new Snowflake(id),
            kind,
            Guild.DirectMessages.Id,
            null,
            name,
            null,
            null,
            null,
            false,
            new Snowflake(id + 1000)
        );

    private static DashboardViewModel CreateDmViewModel(params Channel[] channels)
    {
        var vm = CreateViewModel();
        vm.AvailableGuilds = [Guild.DirectMessages];
        vm.SelectedGuild = Guild.DirectMessages;
        vm.AvailableChannels = channels.Select(c => new ChannelConnection(c, [])).ToArray();
        return vm;
    }

    [Theory]
    [InlineData("222222222222222222", 222222222222222222UL)]
    [InlineData("  222222222222222222 ", 222222222222222222UL)]
    [InlineData("<@222222222222222222>", 222222222222222222UL)]
    [InlineData("<@!222222222222222222>", 222222222222222222UL)]
    public void User_id_input_accepts_bare_ids_and_mentions(string input, ulong expected) =>
        DashboardViewModel.TryParseUserId(input).Should().Be(new Snowflake(expected));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-id")]
    [InlineData("2024-01-01")]
    [InlineData("-5")]
    [InlineData("0")]
    [InlineData("12 34")]
    public void User_id_input_rejects_names_dates_and_junk(string? input) =>
        DashboardViewModel.TryParseUserId(input).Should().BeNull();

    [AvaloniaFact]
    public void Find_is_only_available_for_direct_messages_with_a_query()
    {
        var vm = CreateViewModel();
        typeof(DashboardViewModel)
            .GetField("_discord", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new DiscordClient("fake-token"));

        vm.SelectedGuild = new Guild(new Snowflake(1), "Some server", "");
        vm.DirectMessageUserIdQuery = "222222222222222222";
        vm.IsDirectMessagesGuildSelected.Should().BeFalse();
        vm.FindDirectMessagesByUserIdCommand.CanExecute(null).Should().BeFalse();

        vm.SelectedGuild = Guild.DirectMessages;
        vm.IsDirectMessagesGuildSelected.Should().BeTrue();
        vm.FindDirectMessagesByUserIdCommand.CanExecute(null).Should().BeTrue();

        vm.DirectMessageUserIdQuery = "  ";
        vm.FindDirectMessagesByUserIdCommand.CanExecute(null).Should().BeFalse();
    }

    [AvaloniaFact]
    public void Search_results_narrow_the_list_and_select_the_one_to_one_dm()
    {
        var alice = Dm(1, "Alice");
        var bob = Dm(2, "Bob");
        var group = Dm(3, "Alice, Bob", ChannelKind.DirectGroupTextChat);
        var vm = CreateDmViewModel(alice, bob, group);

        vm.ApplyDirectMessageSearchResults([alice, group]);

        vm.IsDirectMessageSearchActive.Should().BeTrue();
        vm.ClearDirectMessageSearchCommand.CanExecute(null).Should().BeTrue();
        vm.AvailableChannels!.Select(c => c.Channel.Id.Value).Should().Equal(1UL, 3UL);
        vm.SelectedChannels.Select(c => c.Channel.Id.Value).Should().Equal(1UL);
        vm.ExportCommand.CanExecute(null).Should().BeFalse("no client is authenticated here");
    }

    [AvaloniaFact]
    public void Group_only_results_are_all_selected()
    {
        var group = Dm(3, "Alice, Bob", ChannelKind.DirectGroupTextChat);
        var vm = CreateDmViewModel(Dm(1, "Alice"), group);

        vm.ApplyDirectMessageSearchResults([group]);

        vm.SelectedChannels.Select(c => c.Channel.Id.Value).Should().Equal(3UL);
    }

    [AvaloniaFact]
    public void A_newly_opened_dm_stays_in_the_list_after_clearing_and_stays_selected()
    {
        var vm = CreateDmViewModel(Dm(1, "Alice"), Dm(2, "Bob"));
        var reopened = Dm(9, "Carol");

        vm.ApplyDirectMessageSearchResults([reopened]);
        vm.AvailableChannels!.Select(c => c.Channel.Id.Value).Should().Equal(9UL);

        vm.ClearDirectMessageSearchCommand.Execute(null);

        vm.IsDirectMessageSearchActive.Should().BeFalse();
        vm.DirectMessageUserIdQuery.Should().BeNull();
        vm.AvailableChannels!.Select(c => c.Channel.Id.Value).Should().Equal(9UL, 1UL, 2UL);
        vm.SelectedChannels.Select(c => c.Channel.Id.Value).Should().Equal(9UL);
        vm.ClearDirectMessageSearchCommand.CanExecute(null).Should().BeFalse();
    }

    [AvaloniaFact]
    public void Searching_again_while_narrowed_searches_the_full_list()
    {
        var alice = Dm(1, "Alice");
        var bob = Dm(2, "Bob");
        var vm = CreateDmViewModel(alice, bob);

        vm.ApplyDirectMessageSearchResults([alice]);
        vm.ApplyDirectMessageSearchResults([bob]);

        vm.AvailableChannels!.Select(c => c.Channel.Id.Value).Should().Equal(2UL);
        vm.ClearDirectMessageSearchCommand.Execute(null);
        vm.AvailableChannels!.Select(c => c.Channel.Id.Value).Should().Equal(1UL, 2UL);
    }

    // Renders the real DashboardView (under the test app's FluentTheme; see LibraryViewRenderTests
    // for why Material can't be hosted here) and drives the search through the actual TreeView, whose
    // ItemsSource swap is where a bound selection could be dropped.
    [AvaloniaFact]
    public void Dashboard_view_shows_the_search_box_for_dms_and_keeps_the_found_dm_selected()
    {
        var alice = Dm(1, "Alice");
        var bob = Dm(2, "Bob");
        var vm = CreateDmViewModel(alice, bob);

        var view = new DashboardView { DataContext = vm };
        var window = new Window
        {
            Width = 900,
            Height = 600,
            Content = view,
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var searchBox = view.GetVisualDescendants()
            .OfType<TextBox>()
            .Single(tb => tb.Name == "DirectMessageUserIdTextBox");
        searchBox.IsEffectivelyVisible.Should().BeTrue();

        var tree = view.GetVisualDescendants()
            .OfType<TreeView>()
            .Single(t => t.Name == "AvailableChannelsTreeView");

        vm.ApplyDirectMessageSearchResults([bob]);
        Dispatcher.UIThread.RunJobs();

        tree.ItemsSource!.Cast<ChannelConnection>()
            .Select(c => c.Channel.Id.Value)
            .Should()
            .Equal(2UL);
        vm.SelectedChannels.Select(c => c.Channel.Id.Value).Should().Equal(2UL);
        ((TreeViewItem)tree.TreeContainerFromItem(vm.AvailableChannels![0])!)
            .IsSelected.Should()
            .BeTrue();

        var clearButton = view.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.Name == "ClearDirectMessageSearchButton");
        clearButton.IsEffectivelyVisible.Should().BeTrue();

        vm.ClearDirectMessageSearchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        tree.ItemsSource!.Cast<ChannelConnection>().Should().HaveCount(2);
        vm.SelectedChannels.Select(c => c.Channel.Id.Value).Should().Equal(2UL);
        clearButton.IsEffectivelyVisible.Should().BeFalse();

        // Switching to a server hides the box.
        vm.SelectedGuild = new Guild(new Snowflake(5), "Some server", "");
        Dispatcher.UIThread.RunJobs();
        searchBox.IsEffectivelyVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public void Enter_in_the_search_box_does_not_bubble_to_the_window()
    {
        var vm = CreateDmViewModel(Dm(1, "Alice"));
        var view = new DashboardView { DataContext = vm };
        var window = new Window
        {
            Width = 900,
            Height = 600,
            Content = view,
        };

        // Button.IsDefault listens exactly like this: a window-level KeyDown handler that ignores
        // handled events. If this one fires, so would the token box's Pull button.
        var windowSawEnter = false;
        window.AddHandler(
            InputElement.KeyDownEvent,
            (_, e) => windowSawEnter |= e.Key == Key.Enter,
            RoutingStrategies.Bubble
        );

        window.Show();
        Dispatcher.UIThread.RunJobs();

        var searchBox = view.GetVisualDescendants()
            .OfType<TextBox>()
            .Single(tb => tb.Name == "DirectMessageUserIdTextBox");
        searchBox.Focus();
        Dispatcher.UIThread.RunJobs();
        searchBox.IsFocused.Should().BeTrue();

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        windowSawEnter.Should().BeFalse();

        // Sanity check that the probe works: Enter in the token box does reach the window.
        var tokenBox = view.GetVisualDescendants()
            .OfType<TextBox>()
            .Single(tb => tb.Name == "TokenValueTextBox");
        tokenBox.Focus();
        Dispatcher.UIThread.RunJobs();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        windowSawEnter.Should().BeTrue();
    }
}
