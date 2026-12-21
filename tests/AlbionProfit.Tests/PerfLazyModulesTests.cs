using AlbionProfit.App.Common;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Guards the lazy-module fix: the shell's catalog is metadata only, and a module's view
/// model and view are created on first selection and reused afterwards. Fake factories
/// count creations, and the fake view model counts Activate calls, so a regression to
/// eager construction or to activating the UserControl fails these tests.
/// </summary>
public sealed class PerfLazyModulesTests
{
    [Fact]
    public void RealCatalogExposesOrderedFactoriesForAllTwentyOneModules()
    {
        var modules = ModuleCatalog.GetModules();

        Assert.Equal(21, modules.Count);
        Assert.Equal("Alerts", modules[0].Title);
        Assert.Equal("Settings", modules[^1].Title);
        Assert.Equal(21, modules.Select(m => m.Title).Distinct().Count());
        Assert.All(modules, module =>
        {
            Assert.False(string.IsNullOrWhiteSpace(module.Title));
            Assert.False(string.IsNullOrWhiteSpace(module.Glyph));
            Assert.False(string.IsNullOrWhiteSpace(module.Description));
            Assert.NotNull(module.ViewModelFactory);
            Assert.NotNull(module.ViewFactory);
        });
    }

    [Fact]
    public void CatalogConstructionDoesNotCreateViewModelsOrViews()
    {
        var first = Definition("First");
        var second = Definition("Second");

        var items = ModuleCatalog.CreateItems([first.Definition, second.Definition]);

        Assert.Equal(2, items.Count);
        Assert.Equal("First", items[0].Title);
        Assert.Equal("G", items[0].Glyph);
        Assert.Equal("Description of First", items[0].Description);
        Assert.Equal("First", items[0].ToString());
        Assert.Equal(0, first.ViewModelCalls());
        Assert.Equal(0, first.ViewCalls());
        Assert.Equal(0, second.ViewModelCalls());
        Assert.Equal(0, second.ViewCalls());
        Assert.All(items, item => Assert.False(item.IsActivated));
    }

    [Fact]
    public void SelectingModuleCreatesItsViewModelAndViewOnceAndActivatesTheViewModel()
    {
        var module = Definition("Alerts");
        var shell = new MainWindowViewModel(connectServices: false);

        ModuleCatalog.ApplyTo(shell, [module.Definition]);

        var selected = shell.SelectedModule;
        Assert.NotNull(selected);
        Assert.Same(shell.Modules[0], selected);
        Assert.Equal(1, module.ViewModelCalls());
        Assert.Equal(1, module.ViewCalls());
        Assert.Equal(1, module.ViewModel.ActivateCount);
        Assert.Same(module.ViewModel, selected!.ViewModel);
        Assert.True(selected.IsActivated);
        var view = Assert.IsType<FakeView>(selected.View);
        Assert.Same(module.ViewModel, view.DataContext);
    }

    [Fact]
    public void ApplyToDefaultsToFirstModuleAndLeavesTheOtherModulesUnconstructed()
    {
        var first = Definition("First");
        var second = Definition("Second");
        var third = Definition("Third");
        var shell = new MainWindowViewModel(connectServices: false);
        Assert.Null(shell.SelectedModule);

        ModuleCatalog.ApplyTo(shell, [first.Definition, second.Definition, third.Definition]);

        Assert.Same(shell.Modules[0], shell.SelectedModule);
        Assert.Equal(1, first.ViewModelCalls());
        Assert.Equal(1, first.ViewCalls());
        Assert.Equal(0, second.ViewModelCalls());
        Assert.Equal(0, second.ViewCalls());
        Assert.Equal(0, third.ViewModelCalls());
        Assert.Equal(0, third.ViewCalls());
        Assert.False(shell.Modules[1].IsActivated);
        Assert.False(shell.Modules[2].IsActivated);
    }

    [Fact]
    public void ReselectingModulesReusesTheSameViewModelAndViewInstances()
    {
        var first = Definition("First");
        var second = Definition("Second");
        var shell = new MainWindowViewModel(connectServices: false);
        ModuleCatalog.ApplyTo(shell, [first.Definition, second.Definition]);

        var firstItem = shell.Modules[0];
        var secondItem = shell.Modules[1];
        var firstVm = firstItem.ViewModel;
        var firstView = firstItem.View;

        shell.SelectedModule = secondItem;
        shell.SelectedModule = firstItem;
        shell.SelectedModule = firstItem; // same reference: setter must be a no-op

        Assert.Equal(1, first.ViewModelCalls());
        Assert.Equal(1, first.ViewCalls());
        Assert.Equal(1, second.ViewModelCalls());
        Assert.Equal(1, second.ViewCalls());
        Assert.Same(firstVm, firstItem.ViewModel);
        Assert.Same(firstView, firstItem.View);
        Assert.Same(second.ViewModel, secondItem.ViewModel);
        Assert.Same(second.ViewModel, Assert.IsType<FakeView>(secondItem.View).DataContext);
    }

    private static FakeDefinition Definition(string title)
    {
        var viewModel = new CountingViewModel();
        var viewModelCalls = 0;
        var viewCalls = 0;
        var definition = new ModuleDefinition(title, "G", $"Description of {title}",
            () => { viewModelCalls++; return viewModel; },
            dataContext => { viewCalls++; return new FakeView(dataContext); });
        return new FakeDefinition(definition, () => viewModelCalls, () => viewCalls, viewModel);
    }

    private sealed record FakeDefinition(
        ModuleDefinition Definition,
        Func<int> ViewModelCalls,
        Func<int> ViewCalls,
        CountingViewModel ViewModel);

    private sealed class CountingViewModel : IActivatable
    {
        public int ActivateCount { get; private set; }

        public void Activate() => ActivateCount++;
    }

    private sealed class FakeView
    {
        public FakeView(object dataContext) => DataContext = dataContext;

        public object DataContext { get; }
    }
}
