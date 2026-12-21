using System.Reflection;
using System.Runtime.CompilerServices;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 2: an expired snooze must refresh the UI even when no new opportunity arrives.
/// The dedup scan now fires Changed exactly once on the hidden-to-visible transition.
/// </summary>
[Collection("StaticAppServices")]
public sealed class AlertsSnoozeTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(double profit = 5000, double roi = 20) =>
        new("Flipper", "flip", "T4_CLOTH", "Black Market", profit, roi, 2000, 1, 1, Start, 1,
            RequiredSilver: 1000, Origin: "Bridgewatch");

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

    /// <summary>
    /// Headless shell: there is no WPF dispatcher, so wire only the alert subscription and
    /// let AlertCount read the same AlertCenter the test raises on. Mirrors the uninitialized
    /// object pattern used by Wave9UiTests for service-locator-backed view models.
    /// </summary>
    private static MainWindowViewModel NewHeadlessMainViewModel(AlertCenter alerts)
    {
        var vm = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        var handler = (EventHandler)Delegate.CreateDelegate(
            typeof(EventHandler), vm,
            typeof(MainWindowViewModel).GetMethod("Alerts_Changed", BindingFlags.Instance | BindingFlags.NonPublic)!);
        alerts.Changed += handler;
        return vm;
    }

    [Fact]
    public void ExpiredSnoozeFiresChangedOnceAndRefreshesViewModels()
    {
        var previous = AppServices.Alerts;
        var alerts = new AlertCenter();
        SetService(nameof(AppServices.Alerts), alerts);
        try
        {
            var alertViewModel = new AlertCenterViewModel();
            var mainViewModel = NewHeadlessMainViewModel(alerts);

            var centerChanges = 0;
            alerts.Changed += (_, _) => centerChanges++;
            var alertRowsNotifies = 0;
            alertViewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(AlertCenterViewModel.Rows)) alertRowsNotifies++;
            };
            var alertCountNotifies = 0;
            mainViewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.AlertCount)) alertCountNotifies++;
            };

            // Raise, then snooze into the future: Changed announces the hidden state.
            var alert = alerts.Raise(Opp(), Start);
            alerts.Snooze(alert.Id, DateTimeOffset.UtcNow.AddHours(1));
            Assert.DoesNotContain(alertViewModel.Rows, entry => entry.Id == alert.Id);
            Assert.Equal(0, mainViewModel.AlertCount);

            // Advance the clock past the snooze explicitly, then run a scan. No new
            // opportunity arrives; only the dedup path is exercised.
            centerChanges = 0;
            alertRowsNotifies = 0;
            alertCountNotifies = 0;
            alert.SnoozedUntil = DateTimeOffset.UtcNow.AddMinutes(-1);

            alerts.Raise(Opp(), DateTimeOffset.UtcNow);

            Assert.Equal(1, centerChanges);
            Assert.Contains(alerts.Visible(DateTimeOffset.UtcNow), entry => entry.Id == alert.Id);
            Assert.True(alertRowsNotifies >= 1);
            Assert.True(alertCountNotifies >= 1);
            Assert.Contains(alertViewModel.Rows, entry => entry.Id == alert.Id);
            Assert.Equal(1, mainViewModel.AlertCount);

            // A subsequent scan of the now-visible alert must not fire Changed again.
            centerChanges = 0;
            alerts.Raise(Opp(), DateTimeOffset.UtcNow);
            Assert.Equal(0, centerChanges);
        }
        finally
        {
            SetService(nameof(AppServices.Alerts), previous);
        }
    }
}
