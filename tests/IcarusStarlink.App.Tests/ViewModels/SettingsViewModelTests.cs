using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using CommunityToolkit.Mvvm.Messaging;
using IcarusStarlink.App.Messages;
using IcarusStarlink.App.Services;
using IcarusStarlink.App.ViewModels;
using IcarusStarlink.App.Views;
using IcarusStarlink.Catalog;
using IcarusStarlink.Catalog.AppUpdate;
using IcarusStarlink.Catalog.Daedalus;
using IcarusStarlink.Catalog.Jimk72;
using IcarusStarlink.Catalog.Nexus;
using IcarusStarlink.Catalog.Ue4ss;
using IcarusStarlink.Core.Activity;
using IcarusStarlink.Core.Library;
using IcarusStarlink.Core.Nexus;
using IcarusStarlink.Core.Secrets;
using IcarusStarlink.Core.Settings;
using IcarusStarlink.Core.Skins;
using IcarusStarlink.Core.Steam;
using IcarusStarlink.Core.Ue4ss;
using IcarusStarlink.PakIO.DataChanges;
using IcarusStarlink.PakIO.Import;
using IcarusStarlink.PakIO.Install;
using IcarusStarlink.PakIO.Pak;

namespace IcarusStarlink.App.Tests.ViewModels;

/// <summary>
/// SettingsViewModel owns several safety/data-integrity flows — this covers, deliberately, only
/// the three highest-risk ones rather than chasing every method on a ~1400-line class:
///
/// 1. UpdateDataFolderAsync (UpdateDataFolderCommand) — the extraction + Weekly Changes report
///    flow, at the ViewModel layer.
/// 2. VerifyUnrealPakAsync/InstallBundledUnrealPakAsync — the VIEWMODEL's own orchestration
///    (status messages, button-label state) of IUnrealPakInstaller, which already has its own
///    real tests (UnrealPakInstallerTests) for the installer's own internals — not re-tested here.
/// 3. InstallOrUpdateUe4ssAsync/UninstallUe4ssAsync — the riskiest, most complex method in this
///    class: its own doc comment calls this write "more sensitive than either target this app has
///    written to before" (a real write into the game's own Binaries\Win64, replacing its loader),
///    and unlike the UnrealPak flow above, it also layers on a real HTTP download and zip handling
///    before that write happens.
///
/// Every one of SettingsViewModel's six confirmations (first-launch UnrealPak setup, nxm://
/// registration, UE4SS install/update/uninstall, and both app-update confirms) goes through
/// IDialogService rather than ThemedMessageBox.Show, the real-Window-and-blocking-ShowDialog()
/// call SavesViewModelTests' own doc comment describes as having no live Dispatcher/Application
/// to run against in a test host. That seam is what makes InstallOrUpdateUe4ss/UninstallUe4ss
/// testable at all here — same FakeDialogService shape, copied from SavesViewModelTests.
///
/// A second, harder-to-remove risk this class alone has (SavesViewModel's constructor does no such
/// thing): the constructor itself starts several async checks (CheckForGameUpdateAsync,
/// InitializeNexusStatusAsync, RunFirstLaunchSetupAsync — which runs EnsureUnrealPakOnLaunchAsync —
/// then CheckForAppUpdatesAfterSetupAsync and RefreshBackupsSizeAsync). Only first-launch setup has
/// a seam to await (FirstLaunchSetupTask); the rest are fire-and-forget. Harness's own
/// default fakes are deliberately shaped so every one of these returns/no-ops synchronously (a
/// non-null, already-on-disk UnrealPakExePath so EnsureUnrealPakOnLaunchAsync's very first check
/// short-circuits before any await; null LastDataPakHash/stored Nexus key so the other two return
/// at their own first line; Task.FromResult(...) — never Task.Run/Task.Delay — everywhere else) so
/// they complete before the constructor call returns in a normal xunit host (no ambient
/// SynchronizationContext forces a real thread hop for an already-completed await). This is an
/// inherent property of the class, not something introduced by these tests.
/// EnsureUnrealPakOnLaunchAsync's own dialog-driven first-launch-install path is deliberately NOT
/// covered here.
/// </summary>
[Collection(MessengerCollection.Name)]
public sealed partial class SettingsViewModelTests
{
    private static WeeklyChangeReport MakeReport(int changedFileCount) => new(
        DateTimeOffset.UtcNow.AddDays(-7),
        DateTimeOffset.UtcNow,
        Enumerable.Range(0, changedFileCount)
            .Select(i => new ChangedDataFile($"Crafting/D_Fuel{i}.json", IsNewFile: false, IsRemovedFile: false, RemovedRowNames: [], FieldChanges: []))
            .ToList());

    private static HttpMessageHandler CountingHandler(Action onRequest) =>
        new StubHttpMessageHandler(_ =>
        {
            onRequest();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });

    private static HttpMessageHandler SucceedingHandler(byte[] bytes) =>
        new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });

    // =====================================================================================
    // 1. UpdateDataFolderAsync — extraction + Weekly Changes report generation
    // =====================================================================================

    [Fact]
    public async Task UpdateDataFolderCommand_MissingPaths_ShowsGuidance_NeverExtracts()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        vm.IcarusContentPath = null;

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.UnrealPakService.ExtractCallCount);
        Assert.Contains("Set both", vm.DataFolderStatusMessage);
    }

    /// <summary>Appearance › Size of text and controls: saved straight away; a hand-edited value shows as the nearest choice, a broken one as 100%.</summary>
    [Fact]
    public void SelectedUiScale_SavesTheChoice_AndShowsOddSavedValuesAsTheNearestChoice()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        try
        {
            Assert.Equal(1.0, vm.SelectedUiScale);

            vm.SelectedUiScale = 1.5;
            Assert.Equal(1.5, harness.Settings.UiScale);
            Assert.Equal(1.5, IcarusStarlink.App.Utilities.UiScale.Current);

            harness.Settings.UiScale = 1.2;
            Assert.Equal(1.15, vm.SelectedUiScale);
            harness.Settings.UiScale = double.NaN;
            Assert.Equal(1.0, vm.SelectedUiScale);
        }
        finally
        {
            IcarusStarlink.App.Utilities.UiScale.Set(1.0);
        }
    }

    /// <summary>The button rewrote the Data folder while a merge was reading it.</summary>
    [Fact]
    public async Task UpdateDataFolderCommand_WhileOtherWorkRuns_RefusesAndSaysWhat()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(1, null);
        var busy = new object();
        WeakReferenceMessenger.Default.Register<BackgroundWorkRequestMessage>(busy, (_, message) => message.Reply("a merge is being built"));
        try
        {
            await vm.UpdateDataFolderCommand.ExecuteAsync(null);

            Assert.Equal(0, harness.UnrealPakService.ExtractCallCount);
            Assert.Equal("Wait until a merge is being built has finished, then click Refresh game data again.", vm.DataFolderStatusMessage);

            // Merge & Install's own refresh-then-build is that work, so it isn't refused.
            await vm.RefreshGameDataAsync();
            Assert.Equal(1, harness.UnrealPakService.ExtractCallCount);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<BackgroundWorkRequestMessage>(busy);
        }
    }

    [Fact]
    public async Task UpdateDataFolderCommand_Success_WithChanges_SavesReportPersistsHashAndBroadcasts()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        vm.GameDataOutdatedMessage = "stale from a previous check";
        var report = MakeReport(changedFileCount: 3);
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(42, report);
        harness.UnrealPakService.HashToReturn = "hash-after-update";

        var broadcastCount = 0;
        WeakReferenceMessenger.Default.Register<WeeklyChangeReportUpdatedMessage>(this, (_, _) => broadcastCount++);
        try
        {
            await vm.UpdateDataFolderCommand.ExecuteAsync(null);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<WeeklyChangeReportUpdatedMessage>(this);
        }

        Assert.Equal(1, harness.WeeklyChangeReportStore.SaveCallCount);
        // The report as extracted, with the game build added (see ..._SavesTheGameBuildOnTheReport).
        Assert.Same(report.ChangedFiles, harness.WeeklyChangeReportStore.LastSavedReport!.ChangedFiles);
        Assert.Equal("hash-after-update", harness.Settings.LastDataPakHash);
        Assert.NotNull(harness.Settings.LastDataFolderUpdatedAt);
        Assert.Null(vm.GameDataOutdatedMessage);
        Assert.True(vm.HasWeeklyChanges);
        Assert.Contains("Extracted 42 files", vm.DataFolderStatusMessage);
        Assert.Contains("3 JSON file(s) changed", vm.DataFolderStatusMessage);
        Assert.Equal(1, broadcastCount);
        Assert.False(vm.IsUpdatingDataFolder);
        Assert.Contains("last updated", vm.DataFolderSummary);
    }

    /// <summary>Weekly Changes' History names the game build each report was made from.</summary>
    [Fact]
    public async Task UpdateDataFolderCommand_WithChanges_SavesTheGameBuildOnTheReport()
    {
        using var harness = new Harness();
        var gameFolder = Path.Combine(harness.TempDir, "Icarus");
        Directory.CreateDirectory(Path.Combine(harness.TempDir, "steamapps"));
        File.WriteAllText(Path.Combine(harness.TempDir, "steamapps", "appmanifest_1149460.acf"),
            "\"AppState\"\n{\n\t\"appid\"\t\t\"1149460\"\n\t\"buildid\"\t\t\"25956278\"\n}\n");
        harness.Settings.IcarusContentPath = Path.Combine(gameFolder, "Content");
        var vm = harness.BuildViewModel();
        var report = MakeReport(changedFileCount: 2);
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(42, report);

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        var saved = harness.WeeklyChangeReportStore.LastSavedReport!;
        Assert.Equal("25956278", saved.GameBuildId);
        Assert.Same(report.ChangedFiles, saved.ChangedFiles);
    }

    [Fact]
    public async Task UpdateDataFolderCommand_Success_FirstRun_NoChangeReport_SkipsReportStoreSave()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(10, null);

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.WeeklyChangeReportStore.SaveCallCount);
        Assert.False(vm.HasWeeklyChanges);
        Assert.Contains("first update", vm.DataFolderStatusMessage);
        Assert.NotNull(harness.Settings.LastDataFolderUpdatedAt);
    }

    /// <summary>A refresh that finds nothing changed (an extra click, no game update) adds no empty report to Weekly Changes.</summary>
    [Fact]
    public async Task UpdateDataFolderCommand_NoFilesChanged_SavesNoReport()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(10, MakeReport(changedFileCount: 0));

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.WeeklyChangeReportStore.SaveCallCount);
        Assert.False(vm.HasWeeklyChanges);
        Assert.Contains("No JSON changes", vm.DataFolderStatusMessage);
        Assert.NotNull(harness.Settings.LastDataFolderUpdatedAt);
    }

    /// <summary>
    /// Regression: a second request while an extraction ran started another one into the same
    /// Data folder, and RefreshGameDataAsync answered "done" at once while the first still ran.
    /// </summary>
    [Fact]
    public async Task RefreshGameData_WhileOneRuns_JoinsItInsteadOfStartingAnother()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(10, null);
        var gate = new TaskCompletionSource();
        harness.UnrealPakService.ExtractGate = gate;

        var first = vm.RefreshGameDataAsync();
        var second = vm.UpdateDataFolderCommand.ExecuteAsync(null);
        var third = vm.RefreshGameDataAsync();

        Assert.False(third.IsCompleted, "a caller was told the data was refreshed while the extraction still ran");
        Assert.False(vm.UpdateDataFolderCommand.CanExecute(null));
        gate.SetResult();
        await Task.WhenAll(first, second, third);

        Assert.Equal(1, harness.UnrealPakService.ExtractCallCount);
        Assert.True(vm.UpdateDataFolderCommand.CanExecute(null));
    }

    [Fact]
    public async Task UpdateDataFolderCommand_ExtractThrows_UnrealPakHealthy_ShowsRawExceptionMessage()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractException = new InvalidOperationException("disk full");
        harness.UnrealPakInstaller.VerifyResult = new UnrealPakVerifyResult(UnrealPakHealth.Ok, "4.27.0", null);

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Equal("Refresh failed: disk full", vm.DataFolderStatusMessage);
        Assert.Equal(0, harness.WeeklyChangeReportStore.SaveCallCount);
        Assert.False(vm.IsUpdatingDataFolder);
        Assert.Null(harness.Settings.LastDataFolderUpdatedAt);
    }

    [Fact]
    public async Task UpdateDataFolderCommand_ExtractThrows_UnrealPakBroken_PointsAtReinstall()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractException = new InvalidOperationException("boom");
        harness.UnrealPakInstaller.VerifyResult = new UnrealPakVerifyResult(UnrealPakHealth.Broken, null, "missing DLL");

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Contains("your UnrealPak.exe copy looks broken", vm.DataFolderStatusMessage);
        Assert.Contains("Reinstall", vm.DataFolderStatusMessage);
    }

    // =====================================================================================
    // 2. VerifyUnrealPakAsync / InstallBundledUnrealPakAsync — the VIEWMODEL's own
    //    orchestration of IUnrealPakInstaller (status messages, button-label state); the
    //    installer's own internals are covered separately by UnrealPakInstallerTests.
    // =====================================================================================

    [Fact]
    public async Task VerifyUnrealPakCommand_NoPathSet_ShowsGuidance_NeverCallsInstaller()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        vm.UnrealPakExePath = null;

        await vm.VerifyUnrealPakCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.UnrealPakInstaller.VerifyCallCount);
        Assert.Contains("No UnrealPak.exe set", vm.UnrealPakStatusMessage);
    }

    public static IEnumerable<object[]> VerifyHealthCases()
    {
        yield return [new UnrealPakVerifyResult(UnrealPakHealth.Ok, "4.27.0", null), "UE4, matches Icarus"];
        yield return [new UnrealPakVerifyResult(UnrealPakHealth.Ok, "5.1.0", null), "WARNING: not a UE4 build"];
        yield return [new UnrealPakVerifyResult(UnrealPakHealth.Missing, null, "no file there"), "Not found at that path"];
        yield return [new UnrealPakVerifyResult(UnrealPakHealth.Broken, null, "bad dll"), "Broken copy"];
    }

    [Theory]
    [MemberData(nameof(VerifyHealthCases))]
    public async Task VerifyUnrealPakCommand_ReportsHealthAccordingly(UnrealPakVerifyResult result, string expectedSubstring)
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakInstaller.VerifyResult = result;

        await vm.VerifyUnrealPakCommand.ExecuteAsync(null);

        Assert.Contains(expectedSubstring, vm.UnrealPakStatusMessage);
        Assert.Equal(1, harness.UnrealPakInstaller.VerifyCallCount);
        Assert.Equal(harness.ValidUnrealPakExePath, harness.UnrealPakInstaller.LastVerifiedExePath);
    }

    [Fact]
    public async Task InstallBundledUnrealPakCommand_Success_SetsPathSavesSettingsAndVerifies()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        var installedPath = harness.UnrealPakInstaller.InstalledExePath;
        harness.UnrealPakInstaller.InstallResultPath = installedPath;
        harness.UnrealPakInstaller.VerifyResult = new UnrealPakVerifyResult(UnrealPakHealth.Ok, "4.27.0", null);
        var saveCallsBefore = harness.SettingsService.SaveCallCount;

        await vm.InstallBundledUnrealPakCommand.ExecuteAsync(null);

        Assert.Equal(installedPath, vm.UnrealPakExePath);
        Assert.True(harness.SettingsService.SaveCallCount > saveCallsBefore);
        Assert.Contains("Working — UnrealPak 4.27.0", vm.UnrealPakStatusMessage);
        Assert.Equal("Reinstall UnrealPak", vm.InstallUnrealPakButtonLabel);
        Assert.Equal(1, harness.UnrealPakInstaller.InstallCallCount);
        Assert.Equal(1, harness.UnrealPakInstaller.VerifyCallCount);
    }

    [Fact]
    public async Task InstallBundledUnrealPakCommand_InstallThrows_ShowsInstallFailedMessage_PathUnchanged()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        var originalPath = vm.UnrealPakExePath;
        harness.UnrealPakInstaller.InstallException = new IOException("access denied");

        await vm.InstallBundledUnrealPakCommand.ExecuteAsync(null);

        Assert.Equal("Install failed: access denied", vm.UnrealPakStatusMessage);
        Assert.Equal(originalPath, vm.UnrealPakExePath);
        Assert.Equal(0, harness.UnrealPakInstaller.VerifyCallCount);
    }

    // =====================================================================================
    // 3. InstallOrUpdateUe4ssAsync / UninstallUe4ssAsync — the riskiest, most complex method in
    //    this class: its own doc comment calls this write "more sensitive than either target this
    //    app has written to before" (a real write into the game's own Binaries\Win64, replacing
    //    its loader), and it layers a real HTTP download + zip handoff on top of that write,
    //    unlike UnrealPak's own local-only install. Both commands' own confirm dialogs go through
    //    IDialogService, which is what makes them testable.
    // =====================================================================================

    /// <summary>No check pressed: Install uses the UE4SS dev build built into Starlink, hash-checked, in the dev-build layout with its licence.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_NoGitHub_InstallsTheBundledCopy()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, BundledUe4ss.Version, BundledUe4ss.Commit);
        var vm = harness.BuildViewModel();
        Assert.True(vm.CanInstallOrUpdateUe4ss);
        Assert.Equal($"Install {BundledUe4ss.Label}", vm.Ue4ssInstallButtonLabel);
        Assert.Equal("4.0.0 (official release)", BundledUe4ss.Label);
        Assert.Equal("UE4SS_v4.0.0.zip", BundledUe4ss.FileName);

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.Contains("UE4SS_bundled_", harness.Ue4ssLoaderInstallService.LastDownloadedZipPath);
        Assert.Contains("ue4ss/UE4SS.dll", harness.Ue4ssLoaderInstallService.LastZipEntries);
        Assert.Contains("dwmapi.dll", harness.Ue4ssLoaderInstallService.LastZipEntries);
        Assert.Contains("ue4ss/LICENSE", harness.Ue4ssLoaderInstallService.LastZipEntries);
        Assert.Equal(BundledUe4ss.Commit, harness.Ue4ssLoaderInstallService.LastKnownCommit);
        Assert.False(File.Exists(harness.Ue4ssLoaderInstallService.LastDownloadedZipPath));
        Assert.Equal($"Installed UE4SS {BundledUe4ss.Label}.", vm.Ue4ssStatusMessage);
        Assert.Equal("Reinstall", vm.Ue4ssInstallButtonLabel);
    }

    /// <summary>Regression: the Library's "install UE4SS" bar runs this command directly, and nothing stopped it starting while an uninstall (or another install) was writing Binaries\Win64.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_WhileUninstalling_DoesNothing()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        var vm = harness.BuildViewModel();
        vm.IsUninstallingUe4ss = true;

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
    }

    /// <summary>GitHub is only asked when the user presses Check for updates, never on its own.</summary>
    [Fact]
    public void Constructor_DoesNotAskGitHubAboutUe4ss()
    {
        using var harness = new Harness();
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1", "1c1a1497");

        var vm = harness.BuildViewModel();

        Assert.Equal(0, harness.Ue4ssReleaseClient.DevBuildCallCount);
        Assert.Equal(0, harness.Ue4ssReleaseClient.OlderBuildsCallCount);
        // No GitHub needed to know 4.0.0 is newer than any 3.0.1 build.
        Assert.Equal("3.0.1 dev build 1c1a1497 installed — 4.0.0 (official release) available.", vm.Ue4ssStatusText);
        Assert.Equal("Update to 4.0.0 (official release)", vm.Ue4ssInstallButtonLabel);
    }

    /// <summary>The list starts with the build inside Starlink and the newest dev build, in plain words, and picking one asks GitHub nothing.</summary>
    [Fact]
    public void Ue4ssBuildChoices_StartOnTheBuiltInBuild_AndPickingAsksGitHubNothing()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();

        Assert.Equal(
            ["Built into Starlink: 4.0.0 (official release) (no download)", "Newest dev build (asks GitHub when you install)"],
            vm.Ue4ssBuildChoices.Select(c => c.Label));
        Assert.Same(vm.Ue4ssBuildChoices[0], vm.SelectedUe4ssBuildChoice);

        vm.SelectedUe4ssBuildChoice = vm.Ue4ssBuildChoices[1];

        Assert.Equal("Install the newest dev build", vm.Ue4ssInstallButtonLabel);
        Assert.Equal(0, harness.Ue4ssReleaseClient.DevBuildCallCount);
    }

    /// <summary>"Newest dev build" picked without a check first: pressing Install is the click that asks GitHub, and the confirmation names the build it found.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_NewestDevBuildPicked_AsksGitHubThenNamesTheBuild()
    {
        using var harness = new Harness(dialogConfirmResult: true, httpHandler: SucceedingHandler([1, 2, 3]));
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 6, "ef15eba8");
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, "4.0.0", "ef15eba8");
        var vm = harness.BuildViewModel();
        vm.SelectedUe4ssBuildChoice = vm.Ue4ssBuildChoices[1];

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.Ue4ssReleaseClient.DevBuildCallCount);
        Assert.Contains("downloads UE4SS 4.0.0 dev build 6 from GitHub", harness.DialogService.LastConfirmMessage);
        Assert.Equal("ef15eba8", harness.Ue4ssLoaderInstallService.LastKnownCommit);
        Assert.Equal("Installed UE4SS 4.0.0 dev build 6.", vm.Ue4ssStatusMessage);
        Assert.Equal("Newest dev build: 4.0.0 dev build 6 (download)", vm.Ue4ssBuildChoices[1].Label);
        Assert.Equal("4.0.0 dev build 6 installed.", vm.Ue4ssStatusText);
    }

    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_NewestDevBuildPicked_GitHubDown_InstallsNothing()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        var vm = harness.BuildViewModel();
        vm.SelectedUe4ssBuildChoice = vm.Ue4ssBuildChoices[1];

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.Contains("GitHub didn't answer", vm.Ue4ssStatusMessage);
    }

    /// <summary>Show older builds asks GitHub once, adds the archived builds in plain words, and an older pick is downloaded, installed and named as older, never refused.</summary>
    [Fact]
    public async Task ShowOlderUe4ssBuilds_AddsThemToTheList_AndAnOlderOneInstalls()
    {
        using var harness = new Harness(dialogConfirmResult: true, httpHandler: SucceedingHandler([1, 2, 3]));
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "4.0.0", Ue4ssBuild.Official400Commit[..8]);
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, "3.0.1", "aea3ed6e");
        harness.Ue4ssLoaderInstallService.NativeMods = ["NoStability"];
        harness.Ue4ssReleaseClient.OlderBuilds =
        [
            new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/4-1.zip", null, 1, "f54b7332"),
            new Ue4ssReleaseInfo("3.0.1", "https://example.invalid/1221.zip", null, 1221, "aea3ed6e"),
            new Ue4ssReleaseInfo("3.0.1", "https://example.invalid/301.zip", null, null, Ue4ssBuild.OfficialReleaseCommit),
        ];
        var vm = harness.BuildViewModel();
        Assert.Equal("Reinstall", vm.Ue4ssInstallButtonLabel);

        await vm.ShowOlderUe4ssBuildsCommand.ExecuteAsync(null);
        await vm.ShowOlderUe4ssBuildsCommand.ExecuteAsync(null); // a second press adds nothing twice

        Assert.Equal(
            ["Dev build: 4.0.0 dev build 1 (download)", "Older: 3.0.1 dev build 1221 (download)", "Older: 3.0.1 (official release) (download)"],
            vm.Ue4ssBuildChoices.Skip(2).Select(c => c.Label));
        Assert.Equal("The older builds are already in the list.", vm.Ue4ssStatusMessage);

        vm.SelectedUe4ssBuildChoice = vm.Ue4ssBuildChoices[3];
        Assert.Equal("Install 3.0.1 dev build 1221 (older)", vm.Ue4ssInstallButtonLabel);

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        var confirm = harness.DialogService.LastConfirmMessage;
        Assert.Contains("downloads UE4SS 3.0.1 dev build 1221 from GitHub", confirm);
        Assert.Contains("replaces it with an older build", confirm);
        Assert.Contains("This changes UE4SS 4 to UE4SS 3", confirm);
        // Going down, nobody is waiting for an author to update a mod.
        Assert.Contains("C++ mods made for UE4SS 4 may not load on UE4SS 3. Your C++ mods: NoStability.", confirm);
        Assert.DoesNotContain("until their authors update them", confirm);
        Assert.Equal(1, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.Equal("aea3ed6e", harness.Ue4ssLoaderInstallService.LastKnownCommit);
        Assert.Equal("3.0.1 dev build 1221 installed.", vm.Ue4ssStatusText);
    }

    [Fact]
    public async Task ShowOlderUe4ssBuilds_GitHubDown_SaysSoAndKeepsTheList()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();

        await vm.ShowOlderUe4ssBuildsCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Ue4ssBuildChoices.Count);
        Assert.Contains("Couldn't list the older UE4SS builds", vm.Ue4ssStatusMessage);
    }

    /// <summary>The user's rule: going from UE4SS 3 to 4 never refuses a mod. The confirmation adds a note naming the C++ mods that may not load yet and where to see what works.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_MajorVersionChange_NotesTheCppModsAndNeverRefuses()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1", "83330635");
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, BundledUe4ss.Version, BundledUe4ss.Commit);
        harness.Ue4ssLoaderInstallService.NativeMods = ["IcarusStutterFix", "NoStability"];
        var vm = harness.BuildViewModel();

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        var confirm = harness.DialogService.LastConfirmMessage;
        Assert.Equal("Update UE4SS", harness.DialogService.LastConfirmTitle);
        Assert.Contains("This changes UE4SS 3 to UE4SS 4. All your mods are kept.", confirm);
        Assert.Contains("These C++ mods may not load until their authors update them for UE4SS 4: IcarusStutterFix, NoStability.", confirm);
        Assert.Contains("each UE4SS mod shows Started or Didn't start", confirm);
        Assert.Equal(1, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.Equal("Updated to UE4SS 4.0.0 (official release).", vm.Ue4ssStatusMessage);
    }

    /// <summary>An old setup (files directly in Binaries\Win64) is named on the status line, and the confirmation says which mods and settings move into the ue4ss folder.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_OldSetup_SaysWhatMovesIntoTheUe4ssFolder()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        var service = harness.Ue4ssLoaderInstallService;
        service.StatusToReturn = new Ue4ssLoaderStatus(false, "3.0.1", Ue4ssBuild.OfficialReleaseCommit[..8], HasOldLayout: true);
        service.OldLayout = new Ue4ssOldLayout.Found(@"C:\Game\Icarus\Binaries\Win64", ["MiniMapa", "NoStability"], ["NoStability"], true, "3.0.1", Ue4ssBuild.OfficialReleaseCommit[..8]);
        service.NativeMods = ["NoStability"];
        service.StatusAfterInstall = new Ue4ssLoaderStatus(true, BundledUe4ss.Version, BundledUe4ss.Commit);
        // What the install really did: the ue4ss folder already had a NoStability, so that one stayed.
        service.MovedOldSetup = new Ue4ssOldLayout.Outcome(["MiniMapa"], ["NoStability"], [], true, @"C:\Backups\UE4SS-Loader\old-layout_1");
        var vm = harness.BuildViewModel();

        Assert.True(vm.Ue4ssHasOldLayout);
        Assert.StartsWith("UE4SS 3.0.1 (official release) is set up the old way", vm.Ue4ssStatusText);
        Assert.Equal("Install 4.0.0 (official release)", vm.Ue4ssInstallButtonLabel);

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        var confirm = harness.DialogService.LastConfirmMessage;
        Assert.Contains("You have UE4SS 3.0.1 (official release).", confirm);
        Assert.Contains("Starlink moves your 2 mods (MiniMapa, NoStability), which ones are on, and your UE4SS settings there", confirm);
        Assert.Contains("backed up first and moved back if the install fails", confirm);
        Assert.Contains("for UE4SS 4: NoStability.", confirm);
        // UE4SS's own old mods are replaced, so the note that every mod is left untouched isn't said.
        Assert.Contains("UE4SS's own old mods (Keybinds, BPModLoaderMod and the like) are replaced by the new build's; if you changed one, your copy is in the backup.", confirm);
        Assert.DoesNotContain("Any mods already in your Mods folder", confirm);
        Assert.Contains("Mods and a UE4SS-settings.ini already in the ue4ss folder are left untouched.", confirm);
        Assert.Equal(1, service.InstallOrUpdateCallCount);
        // The status line is what the install says it did, not what was there before it.
        Assert.Equal(
            @"Installed UE4SS 4.0.0 (official release). Your mod and your UE4SS settings are now in the ue4ss folder. " +
            @"Left in Binaries\Win64, because the ue4ss folder already has one of that name: Mods\NoStability. " +
            @"UE4SS's own old mods (Keybinds and the like) were replaced by the new build's. The old setup is backed up in C:\Backups\UE4SS-Loader\old-layout_1.",
            vm.Ue4ssStatusMessage);
        Assert.False(vm.Ue4ssHasOldLayout);
    }

    /// <summary>Without an old setup the confirmation keeps its usual last note.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_NoOldSetup_SaysModsAreLeftUntouched()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        var vm = harness.BuildViewModel();

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains("Any mods already in your Mods folder", harness.DialogService.LastConfirmMessage);
        Assert.Equal("Installed UE4SS 4.0.0 (official release).", vm.Ue4ssStatusMessage);
    }

    /// <summary>With servers set up, one line says which build the game and each server has.</summary>
    [Fact]
    public async Task Ue4ssInstalledBuildsText_NamesTheGameAndEachServer()
    {
        using var harness = new Harness();
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "4.0.0", Ue4ssBuild.Official400Commit[..8]);
        var withUe4ss = Path.Combine(harness.TempDir, "ServerA");
        var win64 = Path.Combine(withUe4ss, "Icarus", "Binaries", "Win64");
        Directory.CreateDirectory(Path.Combine(win64, "ue4ss"));
        File.WriteAllText(Path.Combine(win64, "dwmapi.dll"), "x");
        File.WriteAllText(Path.Combine(win64, "ue4ss", "UE4SS.dll"), "x");
        File.WriteAllLines(Path.Combine(win64, "ue4ss", "UE4SS.log"), ["UE4SS - v3.0.1 Beta #0 - Git SHA #83330635"]);
        harness.Ue4ssServers = [("Home", withUe4ss), ("Test", Path.Combine(harness.TempDir, "ServerB"))];

        var vm = harness.BuildViewModel();
        // The servers' folders are read off the UI thread; the line is set when that is done.
        await vm.Ue4ssInstalledBuildsRead;

        Assert.True(vm.HasUe4ssInstalledBuildsText);
        // 83330635 is the dev build the last Starlink came with: still named by its number.
        Assert.StartsWith(
            "Your game has 4.0.0 (official release). Server Home has 3.0.1 dev build 1181. Server Test has no UE4SS.",
            vm.Ue4ssInstalledBuildsText);
    }

    /// <summary>A player updating from the last Starlink has its dev build 1181: still named by number, though it is no longer the build inside Starlink.</summary>
    [Fact]
    public void Ue4ssInstalledLabel_TheDevBuildAnEarlierStarlinkCameWith_KeepsItsBuildNumber()
    {
        using var harness = new Harness();
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1", "83330635");

        var vm = harness.BuildViewModel();

        Assert.Equal("3.0.1 dev build 1181", vm.Ue4ssInstalledLabel);
    }

    [Fact]
    public void Ue4ssInstalledBuildsText_NoServers_IsHidden()
    {
        using var harness = new Harness();

        var vm = harness.BuildViewModel();

        Assert.False(vm.HasUe4ssInstalledBuildsText);
    }

    /// <summary>The check found the same build that comes with Starlink: no download.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_GitHubSameAsBundled_UsesTheBundledCopy()
    {
        using var harness = new Harness(dialogConfirmResult: true, httpHandler: SucceedingHandler([1, 2, 3]));
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo(BundledUe4ss.Version, "https://example.invalid/UE4SS.zip", null, BundledUe4ss.BuildNumber, BundledUe4ss.Commit);
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);
        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains("UE4SS_bundled_", harness.Ue4ssLoaderInstallService.LastDownloadedZipPath);
    }

    /// <summary>A manual check finds a newer dev build: Update offers it, and the confirmation names the user's C++ mods, which are tied to one build.</summary>
    [Fact]
    public async Task CheckForUe4ssUpdate_NewerBuild_OffersUpdateAndWarnsAboutCppMods()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        // Same version, and the installed build's number isn't known: only here is GitHub asked which commit is later.
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "4.0.0", "1c1a1497");
        harness.Ue4ssLoaderInstallService.NativeMods = ["IcarusStutterFix", "NoStability"];
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        harness.Ue4ssReleaseClient.OrderToReturn = Ue4ssBuildOrder.Newer;
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.Ue4ssReleaseClient.DevBuildCallCount);
        Assert.Equal(("1c1a1497", "abcdef12"), harness.Ue4ssReleaseClient.LastCompared);
        Assert.Equal("Update to 4.0.0 dev build 1200", vm.Ue4ssInstallButtonLabel);
        Assert.Equal("4.0.0 dev build 1c1a1497 installed — 4.0.0 dev build 1200 available.", vm.Ue4ssStatusText);
        Assert.Same(vm.Ue4ssBuildChoices[1], vm.SelectedUe4ssBuildChoice);
        Assert.Equal("UE4SS 4.0.0 dev build 1200 is available.", vm.Ue4ssStatusMessage);

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal("Update UE4SS", harness.DialogService.LastConfirmTitle);
        Assert.Contains("downloads UE4SS 4.0.0 dev build 1200 from GitHub", harness.DialogService.LastConfirmMessage);
        Assert.Contains("IcarusStutterFix, NoStability", harness.DialogService.LastConfirmMessage);
        Assert.Contains("C++ mods", harness.DialogService.LastConfirmMessage);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
    }

    /// <summary>
    /// Regression: on the official UE4SS 4.0.0 (built into Starlink), Check for update picked the
    /// newer nightly dev build and called it an update. A dev build is a test build: it's named and
    /// can still be picked, but the list stays on the official build and the button stays Reinstall.
    /// </summary>
    [Fact]
    public async Task CheckForUe4ssUpdate_OnTheOfficialRelease_NamesTheDevBuildButDoesntOfferIt()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "4.0.0", Ue4ssBuild.Official400Commit[..8]);
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1250, "abcdef12");
        harness.Ue4ssReleaseClient.OrderToReturn = Ue4ssBuildOrder.Newer;
        var vm = harness.BuildViewModel();
        var before = vm.SelectedUe4ssBuildChoice;

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);

        Assert.Same(before, vm.SelectedUe4ssBuildChoice);
        Assert.Equal("Reinstall", vm.Ue4ssInstallButtonLabel);
        Assert.StartsWith("You have the official UE4SS 4.0.0. The newest dev build on GitHub is 4.0.0 dev build 1250.", vm.Ue4ssStatusMessage);
        Assert.Contains("isn't offered as an update", vm.Ue4ssStatusMessage);
        Assert.Contains(vm.Ue4ssBuildChoices, c => c.Kind == Ue4ssBuildChoiceKind.NewestDev && c.Label.Contains("1250"));
    }

    /// <summary>The old official 3.0.1 is still pointed at the official 4.0.0 built into Starlink, not the dev build.</summary>
    [Fact]
    public async Task CheckForUe4ssUpdate_OnOfficial301_PointsAtTheBuiltInOfficialBuild()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1", Ue4ssBuild.OfficialReleaseCommit[..8]);
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1250, "abcdef12");
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);

        Assert.Equal($"Update to {BundledUe4ss.Label}", vm.Ue4ssInstallButtonLabel);
        Assert.Contains($"The one built into Starlink ({BundledUe4ss.Label}) is newer: press Update to {BundledUe4ss.Label}.", vm.Ue4ssStatusMessage);
    }

    /// <summary>Already on the newest build: up to date, Reinstall, and no C++ warning (nothing changes).</summary>
    [Fact]
    public async Task CheckForUe4ssUpdate_SameBuild_SaysUpToDate()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "4.0.0", "abcdef12");
        harness.Ue4ssLoaderInstallService.NativeMods = ["NoStability"];
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);
        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal("You have the newest UE4SS dev build.", vm.Ue4ssStatusMessage);
        Assert.Equal("4.0.0 dev build 1200 installed (up to date).", vm.Ue4ssStatusText);
        Assert.Equal("Reinstall", vm.Ue4ssInstallButtonLabel);
        Assert.DoesNotContain("C++", harness.DialogService.LastConfirmMessage);
    }

    /// <summary>The old official v3.0.1 is older than any dev build, without asking GitHub to compare.</summary>
    [Fact]
    public void OfficialRelease_IsOfferedTheBundledDevBuildAsAnUpdate()
    {
        using var harness = new Harness();
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1", Ue4ssBuild.OfficialReleaseCommit[..8]);

        var vm = harness.BuildViewModel();

        Assert.Equal($"Update to {BundledUe4ss.Label}", vm.Ue4ssInstallButtonLabel);
        Assert.StartsWith("3.0.1 (official release) installed", vm.Ue4ssStatusText);
    }

    [Fact]
    public async Task CheckForUe4ssUpdate_GitHubDown_SaysSoAndKeepsTheBundledBuild()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);

        Assert.Contains("Couldn't check for a newer UE4SS", vm.Ue4ssStatusMessage);
        Assert.Equal($"Install {BundledUe4ss.Label}", vm.Ue4ssInstallButtonLabel);
    }

    /// <summary>Regression: a UE4SS install, install from a zip, or removal that worked left nothing in the activity log; only failures were written there.</summary>
    [Fact]
    public async Task Ue4ssInstallFromZipAndUninstall_EachLeaveALineInTheActivityLog()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, BundledUe4ss.Version, BundledUe4ss.Commit);
        harness.Ue4ssLoaderInstallService.StatusAfterUninstall = new Ue4ssLoaderStatus(false, null);
        var vm = harness.BuildViewModel();

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);
        Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Success && e.Message == $"Installed UE4SS {BundledUe4ss.Label}.");

        harness.DialogService.FileToPick = @"C:\Downloads\UE4SS_v4.0.0.zip";
        await vm.InstallUe4ssFromZipCommand.ExecuteAsync(null);
        Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Success && e.Message.EndsWith("from UE4SS_v4.0.0.zip.", StringComparison.Ordinal));

        await vm.UninstallUe4ssCommand.ExecuteAsync(null);
        Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Success && e.Message == "UE4SS removed. A backup was kept.");
    }

    /// <summary>An install over an existing UE4SS ends by saying the player's settings and mods are as they were and where the old build is kept; a mod that changed is named and logged as a warning.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ss_OverAnExistingSetup_SaysWhatIsLeftOfIt_AndNamesWhatChanged()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1", "83330635");
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, BundledUe4ss.Version, BundledUe4ss.Commit);
        var ue4ss = Ue4ssGamePaths.ResolveLoaderFolder(harness.Settings.IcarusContentPath!);
        Directory.CreateDirectory(Path.Combine(ue4ss, "Mods", "StorageLink", "Scripts"));
        File.WriteAllText(Path.Combine(ue4ss, "UE4SS-settings.ini"), "[General]\n");
        File.WriteAllText(Path.Combine(ue4ss, "Mods", "StorageLink", "Scripts", "main.lua"), "-- mine");
        File.WriteAllText(Path.Combine(ue4ss, "Mods", "StorageLink", "enabled.txt"), "");
        var vm = harness.BuildViewModel();

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains(" Checked: your UE4SS settings and your mod are as they were (it's on). The UE4SS you had before is in ", vm.Ue4ssStatusMessage);
        Assert.EndsWith(@"UE4SS-Loader.", vm.Ue4ssStatusMessage);
        Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Success && e.Message == vm.Ue4ssStatusMessage);

        // The next install takes the mod's switch away: that is named, and logged as a warning.
        harness.Ue4ssLoaderInstallService.OnInstall = () => File.Delete(Path.Combine(ue4ss, "Mods", "StorageLink", "enabled.txt"));
        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains(" Check these: StorageLink was on and is now off. The rest is as it was.", vm.Ue4ssStatusMessage);
        Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Warning && e.Message == vm.Ue4ssStatusMessage);
    }

    [Fact]
    public async Task InstallUe4ssFromZip_InstallsThePickedZip_AndCancelDoesNothing()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, "3.0.1", "1ba38db4");
        var vm = harness.BuildViewModel();
        harness.DialogService.FileToPick = null;

        await vm.InstallUe4ssFromZipCommand.ExecuteAsync(null);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);

        harness.DialogService.FileToPick = @"C:\Downloads\UE4SS_v3.0.1-1176-g1ba38db4.zip";
        await vm.InstallUe4ssFromZipCommand.ExecuteAsync(null);

        Assert.Equal(@"C:\Downloads\UE4SS_v3.0.1-1176-g1ba38db4.zip", harness.Ue4ssLoaderInstallService.LastDownloadedZipPath);
        // The zip's GitHub name says which build it is, so Starlink records it.
        Assert.Equal("1ba38db4", harness.Ue4ssLoaderInstallService.LastKnownCommit);
        Assert.Equal("Installed UE4SS 3.0.1 dev build 1ba38db4 from UE4SS_v3.0.1-1176-g1ba38db4.zip.", vm.Ue4ssStatusMessage);
        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
    }

    [Fact]
    public async Task InstallUe4ssFromZip_ABadZip_ReportsTheInstallersReason()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.InstallOrUpdateException = new InvalidOperationException("This UE4SS archive doesn't have the expected layout");
        var vm = harness.BuildViewModel();
        harness.DialogService.FileToPick = @"C:\Downloads\something.zip";

        await vm.InstallUe4ssFromZipCommand.ExecuteAsync(null);

        Assert.Contains("expected layout", vm.Ue4ssStatusMessage);
        Assert.False(vm.IsInstallingUe4ss);
    }

    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_Declined_DoesNotDownloadOrInstall()
    {
        // The check runs first so the install would really download (the GitHub build is newer
        // than the bundled one); without it the bundled copy is used and no download is possible.
        var requests = 0;
        using var harness = new Harness(dialogConfirmResult: false, httpHandler: CountingHandler(() => requests++));
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        var vm = harness.BuildViewModel();
        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(0, requests);
        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.False(vm.IsInstallingUe4ss);
    }

    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_Confirmed_DownloadsInstallsAndRefreshesStatus()
    {
        var payloadBytes = new byte[] { 1, 2, 3, 4 };
        using var harness = new Harness(dialogConfirmResult: true, httpHandler: SucceedingHandler(payloadBytes));
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        harness.Ue4ssLoaderInstallService.StatusAfterInstall = new Ue4ssLoaderStatus(true, "4.0.0", "abcdef12");
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);
        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.Equal(vm.IcarusContentPath, harness.Ue4ssLoaderInstallService.LastIcarusContentPath);
        Assert.Contains("UE4SS_", harness.Ue4ssLoaderInstallService.LastDownloadedZipPath);
        Assert.False(File.Exists(harness.Ue4ssLoaderInstallService.LastDownloadedZipPath));
        Assert.True(vm.IsUe4ssInstalled);
        Assert.Equal("abcdef12", vm.Ue4ssInstalledCommit);
        Assert.Equal("abcdef12", harness.Ue4ssLoaderInstallService.LastKnownCommit);
        Assert.Equal("Installed UE4SS 4.0.0 dev build 1200.", vm.Ue4ssStatusMessage);
        Assert.Empty(harness.Ue4ssLoaderInstallService.LastZipEntries); // the fake download isn't a real zip
        Assert.False(vm.IsInstallingUe4ss);
    }

    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_DownloadFails_ShowsInstallFailedMessage()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);
        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains("Install failed:", vm.Ue4ssStatusMessage);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.False(vm.IsInstallingUe4ss);
    }

    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_DigestMismatch_AbortsBeforeInstallAndShowsFailedMessage()
    {
        // A real bug found live: unlike this app's own self-update (AppUpdateClient), the UE4SS
        // loader download had no integrity check at all — a corrupted or tampered download would
        // be handed straight to InstallOrUpdateAsync and written into the game's own
        // Binaries\Win64 folder with nothing to catch it.
        var payloadBytes = "zip-bytes"u8.ToArray();
        using var harness = new Harness(dialogConfirmResult: true, httpHandler: SucceedingHandler(payloadBytes));
        var wrongDigest = "sha256:" + new string('0', 64);
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", wrongDigest, 1200, "abcdef12");
        var vm = harness.BuildViewModel();

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);
        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.Contains("Install failed:", vm.Ue4ssStatusMessage);
        Assert.Contains("integrity verification", vm.Ue4ssStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.IsInstallingUe4ss);
    }

    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_ServiceThrows_WhenAlreadyInstalled_ShowsUpdateFailedMessage()
    {
        var payloadBytes = new byte[] { 9, 9 };
        using var harness = new Harness(dialogConfirmResult: true, httpHandler: SucceedingHandler(payloadBytes));
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1", "1c1a1497");
        harness.Ue4ssReleaseClient.OrderToReturn = Ue4ssBuildOrder.Newer;
        harness.Ue4ssLoaderInstallService.InstallOrUpdateException = new IOException("locked file");
        var vm = harness.BuildViewModel();
        Assert.True(vm.IsUe4ssInstalled);

        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);
        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal("Update failed: locked file", vm.Ue4ssStatusMessage);
        Assert.False(vm.IsInstallingUe4ss);
    }

    [Fact]
    public async Task UninstallUe4ssCommand_NotInstalled_ShowsNothingToRemove_NeverConfirms()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();

        await vm.UninstallUe4ssCommand.ExecuteAsync(null);

        Assert.Contains("nothing to remove", vm.Ue4ssStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.UninstallCallCount);
    }

    [Fact]
    public async Task UninstallUe4ssCommand_Declined_DoesNotUninstall()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1");
        var vm = harness.BuildViewModel();

        await vm.UninstallUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.UninstallCallCount);
        Assert.True(vm.IsUe4ssInstalled);
    }

    [Fact]
    public async Task UninstallUe4ssCommand_Confirmed_ReportsPreservedModsAndRefreshesStatus()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1");
        harness.Ue4ssLoaderInstallService.UserAddedMods = ["MyCoolMod", "AnotherMod"];
        harness.Ue4ssLoaderInstallService.UninstallResult = new Ue4ssUninstallResult(["MyCoolMod", "AnotherMod"], "backup.zip");
        harness.Ue4ssLoaderInstallService.StatusAfterUninstall = new Ue4ssLoaderStatus(false, null);
        var vm = harness.BuildViewModel();

        await vm.UninstallUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.Ue4ssLoaderInstallService.UninstallCallCount);
        Assert.Contains("Your 2 mod(s) were kept", vm.Ue4ssStatusMessage);
        Assert.False(vm.IsUe4ssInstalled);
        // The confirm dialog itself names the preserved mods before anything happens.
        Assert.Contains("MyCoolMod", harness.DialogService.LastConfirmMessage);
        Assert.Contains("AnotherMod", harness.DialogService.LastConfirmMessage);
    }

    [Fact]
    public async Task UninstallUe4ssCommand_ServiceThrows_ShowsUninstallFailedMessage()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1");
        harness.Ue4ssLoaderInstallService.UninstallException = new IOException("in use");
        var vm = harness.BuildViewModel();

        await vm.UninstallUe4ssCommand.ExecuteAsync(null);

        Assert.Equal("Uninstall failed: in use", vm.Ue4ssStatusMessage);
        Assert.True(vm.IsUe4ssInstalled);
    }

    /// <summary>
    /// Regression guard: Install/uninstall write into the game's own Binaries\Win64 folder
    /// (dwmapi.dll, UE4SS.dll) — files the running game process can hold open, exactly the class of
    /// risk SavesViewModel already guards against via IGameProcessChecker. This used to never check
    /// at all.
    /// </summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_GameRunning_RefusesAndNeverDownloads()
    {
        var requests = 0;
        using var harness = new Harness(dialogConfirmResult: true, httpHandler: CountingHandler(() => requests++), gameProcessChecker: new FakeGameProcessChecker(true));
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        var vm = harness.BuildViewModel();
        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null);

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(0, requests);
        Assert.Contains("Icarus is running", vm.Ue4ssStatusMessage);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.False(vm.IsInstallingUe4ss);
    }

    /// <summary>The Library's "Install UE4SS" bar runs this command with Settings not showing, so a refusal only on Settings' status line was no answer at all.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_Refused_AlsoLogsAWarning()
    {
        using var harness = new Harness(dialogConfirmResult: true, gameProcessChecker: new FakeGameProcessChecker(true));
        var vm = harness.BuildViewModel();

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Warning && e.Message.Contains("Icarus is running"));
    }

    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_Fails_AlsoLogsAWarning()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Ue4ssLoaderInstallService.InstallOrUpdateException = new IOException("locked file");
        var vm = harness.BuildViewModel();

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Warning && e.Message == "UE4SS install failed: locked file");
    }

    /// <summary>Browse and Auto-detect only fill the box until Save settings, but UE4SS installed into the box's folder.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_UsesTheSavedGameFolder_NotAnUnsavedOne()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        var saved = harness.Settings.IcarusContentPath;
        var vm = harness.BuildViewModel();
        vm.IcarusContentPath = Path.Combine(harness.TempDir, "SomeOtherGame", "Content");

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Equal(saved, harness.Ue4ssLoaderInstallService.LastIcarusContentPath);
    }

    /// <summary>The late, immediately-before-the-write recheck: not running at the first check (before the confirm dialog), but running by the time the download finished.</summary>
    [Fact]
    public async Task InstallOrUpdateUe4ssCommand_GameStartsRunningDuringDownload_LateCheckRefusesBeforeInstalling()
    {
        var payloadBytes = new byte[] { 1, 2, 3 };
        using var harness = new Harness(
            dialogConfirmResult: true, httpHandler: SucceedingHandler(payloadBytes), gameProcessChecker: new FakeGameProcessChecker(false, true));
        harness.Ue4ssReleaseClient.DevBuildToReturn = new Ue4ssReleaseInfo("4.0.0", "https://example.invalid/UE4SS.zip", null, 1200, "abcdef12");
        var vm = harness.BuildViewModel();
        await vm.CheckForUe4ssUpdateCommand.ExecuteAsync(null); // so the install downloads, as the name says

        await vm.InstallOrUpdateUe4ssCommand.ExecuteAsync(null);

        Assert.Contains("started running", vm.Ue4ssStatusMessage);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.InstallOrUpdateCallCount);
        Assert.False(vm.IsInstallingUe4ss);
    }

    [Fact]
    public async Task UninstallUe4ssCommand_GameRunning_RefusesAndNeverUninstalls()
    {
        using var harness = new Harness(dialogConfirmResult: true, gameProcessChecker: new FakeGameProcessChecker(true));
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1");
        var vm = harness.BuildViewModel();

        await vm.UninstallUe4ssCommand.ExecuteAsync(null);

        Assert.Contains("Icarus is running", vm.Ue4ssStatusMessage);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.UninstallCallCount);
        Assert.True(vm.IsUe4ssInstalled);
    }

    /// <summary>The late, immediately-before-the-write recheck: not running at the first check (before the confirm dialog), but running by the time the user answered it.</summary>
    [Fact]
    public async Task UninstallUe4ssCommand_GameStartsRunningAfterConfirm_LateCheckRefusesBeforeUninstalling()
    {
        using var harness = new Harness(dialogConfirmResult: true, gameProcessChecker: new FakeGameProcessChecker(false, true));
        harness.Ue4ssLoaderInstallService.StatusToReturn = new Ue4ssLoaderStatus(true, "3.0.1");
        var vm = harness.BuildViewModel();

        await vm.UninstallUe4ssCommand.ExecuteAsync(null);

        Assert.Contains("started running", vm.Ue4ssStatusMessage);
        Assert.Equal(0, harness.Ue4ssLoaderInstallService.UninstallCallCount);
        Assert.True(vm.IsUe4ssInstalled);
    }

    // =====================================================================================
    // Harness — builds a real SettingsViewModel with a fake per dependency (this codebase's own
    // established convention — see SavesViewModelTests). Defaults are chosen so the constructor's
    // own five fire-and-forget launch checks all resolve harmlessly (see this file's own top doc
    // comment) without needing to touch any of them from a given test.
    // =====================================================================================

    // =====================================================================================
    // First-launch setup — RunFirstLaunchSetupAsync (game folder → UnrealPak → first extraction)
    // =====================================================================================

    [Fact]
    public async Task FirstLaunch_NoGameFolder_FoundViaSteam_SavesItSilentlyAndFlagsAttention()
    {
        using var harness = new Harness();
        harness.Settings.IcarusContentPath = null;
        var detected = Path.Combine(harness.TempDir, "Steam", "steamapps", "common", "Icarus", "Icarus", "Content");
        harness.SteamInstallLocator.ContentPathToReturn = detected;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(detected, vm.IcarusContentPath);
        Assert.Equal(detected, harness.Settings.IcarusContentPath);
        Assert.Contains("Steam", vm.SavedMessage);
        Assert.Equal(0, harness.DialogService.ConfirmCallCount);
        Assert.True(vm.FirstLaunchSetupNeededAttention);
    }

    [Fact]
    public async Task FirstLaunch_NoGameFolder_SteamCantFindIt_OffersBrowse_DeclinedLeavesGuidance()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.IcarusContentPath = null;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
        Assert.Contains("Icarus folder", harness.DialogService.LastConfirmTitle);
        Assert.Null(vm.IcarusContentPath);
        Assert.Contains("Auto-detect or Browse", vm.SavedMessage);
        Assert.True(vm.FirstLaunchSetupNeededAttention);
    }

    /// <summary>
    /// The first-launch questions ran inside the constructor, so opening
    /// Settings (or an nxm:// link) while one was open resolved the singleton again, built a second
    /// Settings mid-construction, and every question was asked twice. Built through a real DI
    /// container here, with a dialog that resolves Settings while it is open, as the app does.
    /// </summary>
    [Fact]
    public async Task FirstLaunch_SettingsResolvedWhileAQuestionIsOpen_BuildsOneSettingsAndAsksOnce()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.IcarusContentPath = null;
        var built = 0;
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, _ =>
        {
            built++;
            return harness.BuildViewModel();
        });
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        SettingsViewModel? resolvedDuringQuestion = null;
        var resolving = false;
        harness.DialogService.WhileConfirmOpen = () =>
        {
            // Once only: the bug's second Settings asks again, and resolving from there would recurse forever.
            if (resolving)
            {
                return;
            }

            resolving = true;
            resolvedDuringQuestion = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SettingsViewModel>(provider);
        };

        var vm = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SettingsViewModel>(provider);
        await vm.StartFirstLaunchSetup();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(1, built);
        Assert.Same(vm, resolvedDuringQuestion);
        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
    }

    [Fact]
    public async Task FirstLaunch_NoGameFolder_SteamCantFindIt_BrowsedFolderIsSaved()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Settings.IcarusContentPath = null;
        var picked = Path.Combine(harness.TempDir, "Games", "Icarus", "Icarus", "Content");
        harness.DialogService.FolderToPick = picked;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(picked, vm.IcarusContentPath);
        Assert.Equal(picked, harness.Settings.IcarusContentPath);
    }

    [Fact]
    public async Task FirstLaunch_EverythingAlreadySet_IsSilent()
    {
        using var harness = new Harness();
        harness.SteamInstallLocator.ContentPathToReturn = @"C:\somewhere\else\Content";
        var configured = harness.Settings.IcarusContentPath;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(configured, vm.IcarusContentPath);
        Assert.Equal(0, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.UnrealPakService.ExtractCallCount);
        Assert.False(vm.FirstLaunchSetupNeededAttention);
    }

    [Fact]
    public async Task FirstLaunch_PrerequisitesSet_DataNeverExtracted_OffersExtraction_AcceptedRunsItOnce()
    {
        using var harness = new Harness();
        harness.Settings.FirstLaunchSetupCompletedAtUtc = null;
        harness.Settings.LastDataFolderUpdatedAt = null;
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(10, null);

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
        Assert.Contains("Extract game data", harness.DialogService.LastConfirmTitle);
        Assert.Equal(1, harness.UnrealPakService.ExtractCallCount);
        Assert.NotNull(harness.Settings.LastDataFolderUpdatedAt);
        Assert.NotNull(harness.Settings.FirstLaunchSetupCompletedAtUtc);
        Assert.True(vm.FirstLaunchSetupNeededAttention);
    }

    [Fact]
    public async Task FirstLaunch_ExtractionDeclined_NeverExtracts_StillMarksSetupCompleted()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.FirstLaunchSetupCompletedAtUtc = null;
        harness.Settings.LastDataFolderUpdatedAt = null;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.UnrealPakService.ExtractCallCount);
        Assert.Contains("Refresh game data", vm.DataFolderStatusMessage);
        Assert.NotNull(harness.Settings.FirstLaunchSetupCompletedAtUtc);
    }

    /// <summary>Weekly Changes said "Not extracted yet" above a report from the day before; only a refresh writes a report.</summary>
    [Fact]
    public async Task FirstLaunch_ExtractionDeclined_ButAReportExists_SaysWhenItWasLastRefreshed()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.FirstLaunchSetupCompletedAtUtc = null;
        harness.Settings.LastDataFolderUpdatedAt = null;
        harness.WeeklyChangeReportStore.Save(MakeReport(changedFileCount: 0));

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.StartsWith("Last refreshed", vm.DataFolderStatusMessage);
        Assert.DoesNotContain("Not extracted", vm.DataFolderStatusMessage);
        Assert.StartsWith("last updated", vm.DataFolderSummary);
    }

    /// <summary>An install that predates the flow and already extracted its data gets no offer — just marked done so the check stops running.</summary>
    /// <summary>Settings › Maintenance › "Check for updates when Starlink starts": off means no look at launch; the button still checks.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task LaunchUpdateCheck_FollowsTheAutoCheckSetting(bool autoCheck, int expectedCalls)
    {
        using var harness = new Harness();
        harness.Settings.AutoCheckAppUpdates = autoCheck;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();
        for (var i = 0; i < 50 && harness.AppUpdateClient.LatestReleaseCalls < expectedCalls; i++)
        {
            await Task.Delay(10);
        }

        await Task.Delay(50);
        Assert.Equal(expectedCalls, harness.AppUpdateClient.LatestReleaseCalls);
    }

    /// <summary>
    /// A Mod Manager Download of an OLDER Starlink file on its Nexus page was offered as "Install
    /// it as an update?" — one click from a downgrade that the wording hid.
    /// </summary>
    [Fact]
    public async Task NexusLinkForAnOlderStarlink_IsOfferedAsAnOlderVersion_NotAnUpdate()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.AutoCheckAppUpdates = false;
        harness.CredentialStore.Save(CredentialTargets.NexusApiKey, "key");
        var nexus = new IcarusStarlink.App.Tests.Services.FakeStarlinkNexus();
        nexus.Files.Add(new NexusModFile(400, "IcarusStarlink-v1.0.0.zip", "Icarus Starlink", "1.0.0", "OLD_VERSION", false));
        harness.NexusApiClient = nexus;
        var vm = harness.BuildViewModel();

        await vm.OfferUpdateFromNexusLinkAsync("nxm://icarus/mods/330/files/400?key=abc&expires=1700000000&user_id=1");

        Assert.Contains("older", harness.DialogService.LastConfirmMessage);
        Assert.DoesNotContain("as an update", harness.DialogService.LastConfirmMessage);
    }

    /// <summary>Nexus timing out while Starlink asked which file a link is: the user hears why, instead of nothing at all.</summary>
    [Fact]
    public async Task NexusLinkForStarlink_NexusTimesOut_SaysSo()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.AutoCheckAppUpdates = false;
        harness.CredentialStore.Save(CredentialTargets.NexusApiKey, "key");
        harness.NexusApiClient = new IcarusStarlink.App.Tests.Services.FakeStarlinkNexus { FilesError = new TaskCanceledException("timed out") };
        var vm = harness.BuildViewModel();

        await vm.OfferUpdateFromNexusLinkAsync("nxm://icarus/mods/330/files/400?key=abc&expires=1700000000&user_id=1");

        Assert.Contains("Nexus didn't say which version", vm.AppUpdateStatusMessage);
        // The status line only shows on Settings › Maintenance; the warning pops up wherever the player is.
        Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Warning && e.Message.Contains("Nexus didn't say which version"));
    }

    [Fact]
    public async Task FirstLaunch_NxmHandlerNotRegistered_OffersToRegister_AcceptedRegisters()
    {
        using var harness = new Harness();
        harness.Settings.FirstLaunchSetupCompletedAtUtc = null;
        harness.Settings.LastDataFolderUpdatedAt = DateTimeOffset.UtcNow.AddDays(-1);
        harness.NxmProtocolRegistrar.Registered = false;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
        Assert.Contains("Nexus download links", harness.DialogService.LastConfirmTitle);
        Assert.Equal(1, harness.NxmProtocolRegistrar.RegisterCallCount);
        Assert.NotNull(harness.Settings.FirstLaunchSetupCompletedAtUtc);
    }

    [Fact]
    public async Task FirstLaunch_DataAlreadyExtractedBefore_NeverOffers_MarksCompleted()
    {
        using var harness = new Harness();
        harness.Settings.FirstLaunchSetupCompletedAtUtc = null;
        harness.Settings.LastDataFolderUpdatedAt = DateTimeOffset.UtcNow.AddDays(-3);

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(0, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.UnrealPakService.ExtractCallCount);
        Assert.NotNull(harness.Settings.FirstLaunchSetupCompletedAtUtc);
        Assert.False(vm.FirstLaunchSetupNeededAttention);
    }

    /// <summary>Game folder still missing after step 1 (Steam can't find it, Browse declined) — the extraction offer must wait for a later launch, not fire against nothing, and must NOT be marked completed.</summary>
    [Fact]
    public async Task FirstLaunch_GameFolderStillMissing_ExtractionOfferWaitsForALaterLaunch()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.IcarusContentPath = null;
        harness.Settings.FirstLaunchSetupCompletedAtUtc = null;

        var vm = harness.BuildViewModel();
        await vm.StartFirstLaunchSetup();

        Assert.Equal(1, harness.DialogService.ConfirmCallCount);
        Assert.Equal(0, harness.UnrealPakService.ExtractCallCount);
        Assert.Null(harness.Settings.FirstLaunchSetupCompletedAtUtc);
    }

    // ---- Settings › Maintenance › Backups to keep ----

    [Fact]
    public void BackupsToKeep_ShowTheOldCountsByDefault()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();

        Assert.Equal(3, vm.MergedPakBackupsKept);
        Assert.Equal(2, vm.ModBackupsKept);
        Assert.Equal(10, vm.SaveBackupsKept);
        Assert.Equal(10, vm.ServerBackupsKept);
        Assert.Contains("newest 2 of each mod and server", vm.CleanUpBackupsText);
        Assert.Contains("newest 3 merged pak installs", vm.CleanUpBackupsText);
    }

    /// <summary>Each box saves the moment it changes, held to 1..50: 0 can't mean "delete every backup".</summary>
    [Theory]
    [InlineData(7, 7)]
    [InlineData(0, 1)]
    [InlineData(-2, 1)]
    [InlineData(99, 50)]
    public void BackupsToKeep_SavedAndHeldToOneToFifty(int typed, int kept)
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.MergedPakBackupsKept = typed;
        vm.ModBackupsKept = typed;
        vm.SaveBackupsKept = typed;
        vm.ServerBackupsKept = typed;

        Assert.Equal(kept, harness.Settings.MergedPakBackupsKept);
        Assert.Equal(kept, harness.Settings.ModBackupsKept);
        Assert.Equal(kept, harness.Settings.SaveBackupsKept);
        Assert.Equal(kept, harness.Settings.ServerBackupsKept);
        Assert.Equal(kept, vm.ModBackupsKept);
        Assert.True(harness.SettingsService.SaveCallCount > 0);
        // The box shows what was kept, even when that's the value it already had.
        Assert.Contains(nameof(SettingsViewModel.MergedPakBackupsKept), changed);
        Assert.Contains(nameof(SettingsViewModel.CleanUpBackupsText), changed);
    }

    /// <summary>Clean up backups keeps Mod backups of each mod and Merged pak installs of the merged pak, not a fixed 2.</summary>
    [Fact]
    public async Task CleanUpBackups_KeepsTheCountsSetUnderBackupsToKeep()
    {
        using var harness = new Harness(dialogConfirmResult: true);
        harness.Settings.ModBackupsKept = 3;
        harness.Settings.MergedPakBackupsKept = 4;
        var backups = Path.Combine(harness.TempDir, "Backups");
        var mods = Path.Combine(backups, "Mods");
        for (var i = 0; i < 6; i++)
        {
            Directory.CreateDirectory(Path.Combine(mods, $"Homestead_20261016-1{i}0000", "Scripts"));
            File.WriteAllText(Path.Combine(backups, $"zz_zz_ISL-Merged_9999_P_20261016-1{i}0000.pak"), "pak");
        }

        var vm = harness.BuildViewModel();
        await vm.CleanUpBackupsCommand.ExecuteAsync(null);

        Assert.Contains("newest 3 backups of each mod", harness.DialogService.LastConfirmMessage);
        Assert.Contains("newest 4 merged pak installs", harness.DialogService.LastConfirmMessage);
        Assert.Equal(3, Directory.GetDirectories(mods).Length);
        Assert.Equal(4, Directory.GetFiles(backups, "zz_zz_ISL-Merged_9999_P_*.pak").Length);
        Assert.True(File.Exists(Path.Combine(backups, "zz_zz_ISL-Merged_9999_P_20261016-150000.pak")));
    }

    /// <summary>
    /// Regression: with "Check for updates when Starlink starts" off, the first start after an
    /// update never showed What's new, and the version was never recorded as seen.
    /// </summary>
    [Fact]
    public async Task WhatsNew_AfterAnUpdate_ShowsEvenWithTheLaunchCheckOff()
    {
        using var harness = new Harness();
        harness.Settings.AutoCheckAppUpdates = false;
        harness.Settings.LastSeenAppVersion = "1.0.0";
        var vm = harness.BuildViewModel();
        harness.AppUpdateClient.VersionReleaseToReturn = new AppUpdateRelease(vm.InstalledAppVersion, "notes", "https://example.invalid/IcarusStarlink.zip");
        var shown = new List<AppUpdateRelease>();
        vm.ShowWhatsNewAsync = release =>
        {
            shown.Add(release);
            return Task.CompletedTask;
        };

        await vm.StartFirstLaunchSetup();
        await vm.LaunchUpdateCheckTask;

        Assert.Equal(vm.InstalledAppVersion, Assert.Single(shown).Version);
        Assert.Equal([vm.InstalledAppVersion], harness.AppUpdateClient.VersionsAskedFor);
        Assert.Equal(vm.InstalledAppVersion, harness.Settings.LastSeenAppVersion);
        // Still no look for a newer version: that is what the switch turns off.
        Assert.Equal(0, harness.AppUpdateClient.LatestReleaseCalls);
    }

    /// <summary>Regression: What's new only showed when the newest release was exactly the installed one, so a newer release already out hid the notes of the update just installed.</summary>
    [Fact]
    public async Task WhatsNew_ANewerReleaseIsAlreadyOut_StillShowsTheInstalledVersionsNotes()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.AutoCheckAppUpdates = true;
        harness.Settings.LastSeenAppVersion = "1.0.0";
        harness.AppUpdateClient.ReleaseToReturn = new AppUpdateRelease("999.0.0", "later notes", "https://example.invalid/IcarusStarlink.zip");
        var vm = harness.BuildViewModel();
        harness.AppUpdateClient.VersionReleaseToReturn = new AppUpdateRelease(vm.InstalledAppVersion, "notes", "https://example.invalid/IcarusStarlink.zip");
        var shown = new List<AppUpdateRelease>();
        vm.ShowWhatsNewAsync = release =>
        {
            shown.Add(release);
            return Task.CompletedTask;
        };

        await vm.StartFirstLaunchSetup();
        await vm.LaunchUpdateCheckTask;

        Assert.Equal(vm.InstalledAppVersion, Assert.Single(shown).Version);
        Assert.Equal(vm.InstalledAppVersion, harness.Settings.LastSeenAppVersion);
    }

    /// <summary>Offline at the first start after an update: nothing is recorded, so the next start shows What's new.</summary>
    [Fact]
    public async Task WhatsNew_Offline_RecordsNothingSoTheNextStartTriesAgain()
    {
        using var harness = new Harness();
        harness.Settings.AutoCheckAppUpdates = false;
        harness.Settings.LastSeenAppVersion = "1.0.0";
        var vm = harness.BuildViewModel();
        var shown = 0;
        vm.ShowWhatsNewAsync = _ =>
        {
            shown++;
            return Task.CompletedTask;
        };

        await vm.StartFirstLaunchSetup();
        await vm.LaunchUpdateCheckTask;

        Assert.Equal(0, shown);
        Assert.Equal("1.0.0", harness.Settings.LastSeenAppVersion);
    }

    /// <summary>
    /// Regression: on a fresh install with the launch check off, the version was never recorded,
    /// so the next update showed no What's new either. A fresh install itself shows nothing.
    /// </summary>
    [Fact]
    public async Task WhatsNew_FreshInstall_ShowsNothingButRecordsTheVersion()
    {
        using var harness = new Harness();
        harness.Settings.AutoCheckAppUpdates = false;
        harness.Settings.LastSeenAppVersion = null;
        var vm = harness.BuildViewModel();
        var shown = 0;
        vm.ShowWhatsNewAsync = _ =>
        {
            shown++;
            return Task.CompletedTask;
        };

        await vm.StartFirstLaunchSetup();
        await vm.LaunchUpdateCheckTask;

        Assert.Equal(0, shown);
        Assert.Empty(harness.AppUpdateClient.VersionsAskedFor);
        Assert.Equal(vm.InstalledAppVersion, harness.Settings.LastSeenAppVersion);
    }

    /// <summary>
    /// Regression: with settings.json unreadable at start, recording the version as seen saved
    /// settings at once, replacing the newest settings.json before the player could follow the
    /// "close Starlink and start it again" advice.
    /// </summary>
    [Fact]
    public async Task WhatsNew_SettingsUnreadableAtStart_DoesNotSaveSettings()
    {
        using var harness = new Harness();
        harness.Settings.AutoCheckAppUpdates = false;
        harness.Settings.LastSeenAppVersion = "1.0.0";
        harness.SettingsService.LoadProblem = "settings problem";
        var vm = harness.BuildViewModel();
        harness.AppUpdateClient.VersionReleaseToReturn = new AppUpdateRelease(vm.InstalledAppVersion, "notes", "https://example.invalid/IcarusStarlink.zip");
        vm.ShowWhatsNewAsync = _ => Task.CompletedTask;
        var savesBefore = harness.SettingsService.SaveCallCount;

        await vm.StartFirstLaunchSetup();
        await vm.LaunchUpdateCheckTask;

        Assert.Equal(savesBefore, harness.SettingsService.SaveCallCount);
    }

    /// <summary>Regression: every Settings test read and deleted the real %TEMP%\IcarusStarlink-update-outcome.txt, eating a note the real updater had left.</summary>
    [Fact]
    public void UpdateOutcomeNote_IsReadFromTheTempFolderGiven()
    {
        using var harness = new Harness();
        Directory.CreateDirectory(harness.TempFolder);
        var note = Path.Combine(harness.TempFolder, AppUpdateOutcome.TempFileName);
        File.WriteAllText(note, "RolledBack\nThe update didn't install; your previous version is still in place.\n");

        var vm = harness.BuildViewModel();

        Assert.Equal("The update didn't install; your previous version is still in place.", vm.AppUpdateStatusMessage);
        Assert.False(File.Exists(note));
    }

    /// <summary>Regression: Refresh game data left nothing in the Activity panel, so a refresh that failed while another page was open went unseen.</summary>
    [Fact]
    public async Task RefreshGameData_Success_IsLoggedAsASuccess()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(42, null);

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Contains(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Success && e.Message.Contains("42 files"));
    }

    /// <summary>Regression: a failed Refresh game data only showed on the Settings page.</summary>
    [Fact]
    public async Task RefreshGameData_Failure_IsLoggedAsAWarning()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractException = new InvalidOperationException("disk full");
        harness.UnrealPakInstaller.VerifyResult = new UnrealPakVerifyResult(UnrealPakHealth.Ok, "4.27.0", null);

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Contains(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Warning && e.Message.Contains("disk full"));
    }

    /// <summary>Regression: a settings.json that couldn't be read at start ran the whole session on defaults with no word to the player.</summary>
    [Fact]
    public void SettingsFileUnreadableAtStart_SaysSoAtLaunch()
    {
        using var harness = new Harness();
        harness.SettingsService.LoadProblem = "settings problem";

        var vm = harness.BuildViewModel();

        var warning = Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Warning);
        Assert.Equal("settings problem", warning.Message);
        Assert.Equal("settings problem", vm.SavedMessage);
    }

    /// <summary>Regression: a failed Save settings only said "check the logs", with nothing to do about it.</summary>
    [Fact]
    public void Save_Fails_SaysWhatToDo()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.SettingsService.SaveShouldSucceed = false;

        vm.SaveCommand.Execute(null);

        Assert.Contains("Save settings again", vm.SavedMessage);
    }

    [Fact]
    public async Task ExportDiagnostics_AddsModSetupLastCrashAndUe4ssLogTail()
    {
        using var harness = new Harness();
        AddCrashSinceLastInstall(harness);
        WriteUe4ssLog(harness, DateTime.UtcNow);
        harness.ModSetupReport = new ModSetupReport(
            () => [new LibraryEntry { FolderName = "bags", Name = "Better Bags", Author = "a", Version = "1.2", Description = "", FileName = "bags.EXMODZ" }],
            () => harness.Settings,
            mergeQueue: () => new MergeQueueSnapshot(["Better Bags"], "No options active", null));
        var zipPath = Path.Combine(harness.TempDir, "out.zip");
        harness.DialogService.SaveFileToPick = zipPath;
        var vm = harness.BuildViewModel();

        await vm.ExportDiagnosticsCommand.ExecuteAsync(null);

        Assert.StartsWith("Exported", vm.DiagnosticsStatusMessage);
        using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
        string Read(string name)
        {
            using var reader = new StreamReader(Assert.Single(archive.Entries, e => e.FullName == name).Open());
            return reader.ReadToEnd();
        }

        Assert.Contains("1. Better Bags", Read("mod-setup.txt"));
        Assert.Contains("Test crash", Read("last-game-crash.txt"));
        Assert.Contains("Mod loaded", Read("ue4ss-log-tail.txt"));
    }

    /// <summary>A crash folder dated two hours ago, after an install yesterday; returns the crash time.</summary>
    private static DateTime AddCrashSinceLastInstall(Harness harness)
    {
        var crashesFolder = Path.Combine(harness.TempDir, "Crashes");
        var crashDir = Path.Combine(crashesFolder, "UECC-Windows-Test");
        Directory.CreateDirectory(crashDir);
        File.WriteAllText(Path.Combine(crashDir, "CrashContext.runtime-xml"),
            "<FGenericCrashContext><RuntimeProperties><ErrorMessage>Test crash</ErrorMessage></RuntimeProperties></FGenericCrashContext>");
        var crashUtc = DateTime.UtcNow.AddHours(-2);
        Directory.SetCreationTimeUtc(crashDir, crashUtc);
        harness.Settings.LastInstallAtUtc = DateTimeOffset.UtcNow.AddDays(-1);
        harness.CrashesFolder = crashesFolder;
        return crashUtc;
    }

    private static string WriteUe4ssLog(Harness harness, DateTime lastWriteUtc)
    {
        var log = Path.Combine(harness.TempDir, "Binaries", "Win64", "ue4ss", "UE4SS.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllLines(log, ["UE4SS - v3.0.1", "Loading mods", "Mod loaded"]);
        File.SetLastWriteTimeUtc(log, lastWriteUtc);
        return log;
    }

    /// <summary>Regression: the "Icarus crashed since your last install" warning came back at every start until the next install.</summary>
    [Fact]
    public void CrashSinceLastInstall_IsReportedOnce_NotAtEveryStart()
    {
        using var harness = new Harness();
        AddCrashSinceLastInstall(harness);

        harness.BuildViewModel();
        harness.BuildViewModel();

        Assert.Single(harness.ActivityLog.Entries,
            e => e.Kind == ActivityEntryKind.Warning && e.Message.Contains("Icarus crashed since your last install"));
    }

    /// <summary>
    /// Regression: with settings.json unreadable at start, noting a crash as reported saved
    /// settings at once, replacing the newest settings.json before the player could follow the
    /// "close Starlink and start it again" advice.
    /// </summary>
    [Fact]
    public void CrashSinceLastInstall_SettingsUnreadableAtStart_IsReportedWithoutSavingSettings()
    {
        using var harness = new Harness();
        AddCrashSinceLastInstall(harness);
        harness.SettingsService.LoadProblem = "settings problem";

        harness.BuildViewModel();

        Assert.Contains(harness.ActivityLog.Entries, e => e.Message.Contains("Icarus crashed since your last install"));
        Assert.Equal(0, harness.SettingsService.SaveCallCount);
    }

    /// <summary>Regression: the crash warning showed the UE4SS.log of a later game session as the log "at the time of that crash".</summary>
    [Fact]
    public void CrashSinceLastInstall_UE4SSLogFromALaterSession_IsNotShownAsTheCrashTail()
    {
        using var harness = new Harness();
        var crashUtc = AddCrashSinceLastInstall(harness);
        WriteUe4ssLog(harness, crashUtc.AddDays(1));

        harness.BuildViewModel();

        Assert.Contains(harness.ActivityLog.Entries, e => e.Message.Contains("Icarus crashed since your last install"));
        Assert.DoesNotContain(harness.ActivityLog.Entries, e => e.Message.Contains("UE4SS.log tail"));
    }

    /// <summary>The UE4SS.log written by the crashed session is still shown with the crash.</summary>
    [Fact]
    public void CrashSinceLastInstall_UE4SSLogFromThatSession_IsShown()
    {
        using var harness = new Harness();
        var crashUtc = AddCrashSinceLastInstall(harness);
        WriteUe4ssLog(harness, crashUtc.AddMinutes(-1));

        harness.BuildViewModel();

        Assert.Contains(harness.ActivityLog.Entries, e => e.Message.Contains("UE4SS.log tail"));
    }

    /// <summary>Regression: after UnrealPak finished, comparing every game table with the last extraction ran on the UI thread and froze the window.</summary>
    [Fact]
    public async Task RefreshGameData_RunsTheExtractionOffTheCallingThread()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(10, null);

        var previous = SynchronizationContext.Current;
        var callerContext = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(callerContext);
        Task run;
        try
        {
            run = vm.UpdateDataFolderCommand.ExecuteAsync(null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        await run;

        Assert.Equal(1, harness.UnrealPakService.ExtractCallCount);
        Assert.NotSame(callerContext, harness.UnrealPakService.ContextAtExtract);
    }

    /// <summary>Regression: closing Starlink (or Update now) mid-migration or mid-refresh wasn't questioned: Settings never answered the what's-running check.</summary>
    [Fact]
    public void LongJobs_AnswerTheWhatsRunningCheck()
    {
        using var harness = new Harness();
        var vm = harness.BuildViewModel();

        try
        {
            vm.IsMigratingFromImm = true;
            Assert.Contains("classic IMM migration", AppBusyCheck.DescribeRunning());
            vm.IsMigratingFromImm = false;

            vm.IsUpdatingDataFolder = true;
            Assert.Contains("game data refresh", AppBusyCheck.DescribeRunning());
        }
        finally
        {
            vm.IsMigratingFromImm = false;
            vm.IsUpdatingDataFolder = false;
        }

        GC.KeepAlive(vm);
    }

    // ---- Update channel switched while a check runs ----

    private static readonly AppUpdateRelease OldStable = new("1.0.0", "", "https://example.invalid/a.zip", null);
    private static readonly AppUpdateRelease NewBeta = new("99.1.0-beta.1", "", "https://example.invalid/b.zip", null);

    /// <summary>Regression: switching Beta → Stable while the Beta check still ran let the late beta answer win, so Stable offered the beta.</summary>
    [Fact]
    public async Task ChannelSwitchedWhileABetaCheckRuns_TheBetaAnswerIsDropped()
    {
        using var harness = new Harness();
        harness.Settings.UpdateChannel = SettingsViewModel.BetaChannel;
        harness.AppUpdateClient.ReleaseToReturn = OldStable;
        harness.AppUpdateClient.BetaGate = new TaskCompletionSource<AppUpdateRelease?>();
        var vm = harness.BuildViewModel();

        var betaCheck = vm.CheckForAppUpdatesCommand.ExecuteAsync(null);
        vm.UpdateChannel = SettingsViewModel.StableChannel;
        harness.AppUpdateClient.BetaGate.SetResult(NewBeta);
        await betaCheck;

        Assert.Equal("1.0.0", vm.LatestAppUpdateRelease?.Version);
        Assert.DoesNotContain("99.1.0-beta.1", vm.AppUpdateStatusMessage ?? "");
        Assert.False(vm.IsCheckingForAppUpdate);
    }

    /// <summary>Regression: after switching Beta → Stable the beta stayed on offer (Update now would install it) until the Stable check answered.</summary>
    [Fact]
    public async Task SwitchingChannel_DropsTheOtherChannelsOfferAtOnce()
    {
        using var harness = new Harness();
        harness.Settings.UpdateChannel = SettingsViewModel.BetaChannel;
        harness.AppUpdateClient.BetaToReturn = NewBeta;
        var vm = harness.BuildViewModel();
        await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);
        Assert.True(vm.IsAppUpdateAvailable);

        harness.AppUpdateClient.StableGate = new TaskCompletionSource<AppUpdateRelease?>();
        vm.UpdateChannel = SettingsViewModel.StableChannel;

        Assert.Null(vm.LatestAppUpdateRelease);
        Assert.False(vm.IsAppUpdateAvailable);
        harness.AppUpdateClient.StableGate.SetResult(null);
        await (vm.CheckForAppUpdatesCommand.ExecutionTask ?? Task.CompletedTask);
        Assert.False(vm.IsCheckingForAppUpdate);
    }

    /// <summary>Regression: a Mod Manager Download of Starlink itself did nothing at all when no Nexus key was saved.</summary>
    [Fact]
    public async Task NexusLinkForStarlink_NoNexusKey_SaysHowToUpdate()
    {
        using var harness = new Harness(dialogConfirmResult: false);
        harness.Settings.AutoCheckAppUpdates = false;
        var vm = harness.BuildViewModel();

        await vm.OfferUpdateFromNexusLinkAsync("nxm://icarus/mods/330/files/400?key=abc&expires=1700000000&user_id=1");

        Assert.Contains("Sign in to Nexus", vm.AppUpdateStatusMessage);
        Assert.Single(harness.ActivityLog.Entries, e => e.Kind == ActivityEntryKind.Warning && e.Message.Contains("Sign in to Nexus"));
    }

    // ---- Custom skin ----

    /// <summary>Regression: Reload skin file on a file with a stray comma quietly filled every box with the Icarus colours and said "reloaded".</summary>
    [Fact]
    public void ReloadSkinFile_FileNotValidJson_LeavesTheEditorAlone()
    {
        using var harness = new Harness();
        harness.ThemeService.Colors = new Dictionary<string, string> { ["AccentBrush"] = "#FF8A3D" };
        var vm = harness.BuildViewModel();
        var token = Assert.Single(vm.SkinTokens);
        token.Hex = "#123456";

        harness.CustomSkinStore.ProblemToReturn = "it isn't valid JSON";
        vm.ReloadSkinFileCommand.Execute(null);

        Assert.Equal("#123456", vm.SkinTokens.Single().Hex);
        Assert.Contains("Nothing was changed", vm.SkinStatusMessage);
    }

    /// <summary>A broken skin file at start is named on the Appearance tab, not silently shown as the Icarus colours.</summary>
    [Fact]
    public void SkinFileNotValidJsonAtStart_SaysSo()
    {
        using var harness = new Harness();
        harness.ThemeService.Colors = new Dictionary<string, string> { ["AccentBrush"] = "#FF8A3D" };
        harness.CustomSkinStore.ProblemToReturn = "it isn't valid JSON";

        var vm = harness.BuildViewModel();

        Assert.Contains("couldn't be used", vm.SkinStatusMessage);
    }

    // ---- Nexus ----

    /// <summary>Regression: after Yes to the first-launch "Nexus download links" offer, the Nexus tab still said Vortex had the links.</summary>
    [Fact]
    public async Task FirstLaunch_NxmLinksTakenFromVortex_TheNexusTabShowsItAtOnce()
    {
        using var harness = new Harness();
        harness.Settings.FirstLaunchSetupCompletedAtUtc = null;
        harness.Settings.LastDataFolderUpdatedAt = DateTimeOffset.UtcNow.AddDays(-1);
        harness.NxmProtocolRegistrar.Registered = false;
        const string vortex = "\"C:\\Vortex\\Vortex.exe\" -d \"%1\"";
        harness.NxmProtocolRegistrar.OtherHandler = vortex;
        harness.NxmProtocolRegistrar.OtherAppsAfterRegister = [new NxmOtherApp(vortex, [])];
        var vm = harness.BuildViewModel();
        Assert.Equal("Vortex has them now", vm.NxmHandlerHeaderState);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.StartFirstLaunchSetup();

        Assert.Null(vm.NxmHandlerOwner);
        Assert.Contains(nameof(SettingsViewModel.NxmHandlerHeaderState), changed);
        Assert.Single(vm.NxmOtherApps);
        Assert.Contains("Registered", vm.NxmProtocolStatusMessage);
    }

    /// <summary>Regression: a Credential Manager failure after Nexus accepted the key was shown as "Couldn't reach Nexus".</summary>
    [Fact]
    public async Task Authorize_CredentialManagerFails_SaysSoNotCouldntReachNexus()
    {
        using var harness = new Harness();
        harness.NexusApiClient = new IcarusStarlink.App.Tests.Services.FakeStarlinkNexus();
        var vm = harness.BuildViewModel();
        harness.CredentialStore.SaveException = new InvalidOperationException("Windows Credential Manager write failed (Win32 error 1312)");
        vm.NexusApiKeyInput = "abc";

        await vm.AuthorizeNexusCommand.ExecuteAsync(null);

        Assert.Contains("Nexus accepted the key", vm.NexusStatusMessage);
        Assert.DoesNotContain("Couldn't reach Nexus", vm.NexusStatusMessage);
        Assert.Null(vm.NexusSignedInAs);
        Assert.Equal("abc", vm.NexusApiKeyInput);
    }

    // ---- Icarus Content folder ----

    /// <summary>Regression: picking the game folder (steamapps\common\Icarus) was stored as is, so Install copied the merged pak where the game never loads it.</summary>
    [Fact]
    public void BrowseIcarusContentFolder_GameFolderPicked_UsesTheContentFolderInsideIt()
    {
        using var harness = new Harness();
        var gameFolder = Path.Combine(harness.TempDir, "Steam", "common", "Icarus");
        var content = Path.Combine(gameFolder, "Icarus", "Content");
        Directory.CreateDirectory(Path.Combine(content, "Data"));
        File.WriteAllText(Path.Combine(content, "Data", "data.pak"), "pak");
        harness.DialogService.FolderToPick = gameFolder;
        var vm = harness.BuildViewModel();

        vm.BrowseIcarusContentFolderCommand.Execute(null);

        Assert.Equal(content, vm.IcarusContentPath);
        Assert.Contains("Click Save settings", vm.SavedMessage);
    }

    /// <summary>Regression: Save settings said "Saved at …" for any folder, though merging, installing and Refresh game data need the Content folder.</summary>
    [Fact]
    public void Save_FolderWithoutDataPak_SavesButWarns()
    {
        using var harness = new Harness();
        var empty = Path.Combine(harness.TempDir, "SomeFolder");
        Directory.CreateDirectory(empty);
        var vm = harness.BuildViewModel();
        vm.IcarusContentPath = empty;

        vm.SaveCommand.Execute(null);

        Assert.Contains("doesn't look like", vm.SavedMessage);
        Assert.Equal(empty, harness.Settings.IcarusContentPath);
    }

    [Fact]
    public void Save_GameFolderTyped_SavesTheContentFolderInsideIt()
    {
        using var harness = new Harness();
        var gameFolder = Path.Combine(harness.TempDir, "Icarus");
        var content = Path.Combine(gameFolder, "Icarus", "Content");
        Directory.CreateDirectory(Path.Combine(content, "Data"));
        File.WriteAllText(Path.Combine(content, "Data", "data.pak"), "pak");
        var vm = harness.BuildViewModel();
        vm.IcarusContentPath = gameFolder;

        vm.SaveCommand.Execute(null);

        Assert.Equal(content, harness.Settings.IcarusContentPath);
        Assert.Equal(content, vm.IcarusContentPath);
        Assert.Contains("Content folder inside", vm.SavedMessage);
    }

    [Fact]
    public void Save_RightFolder_SaysSavedOnly()
    {
        using var harness = new Harness();
        var content = Path.Combine(harness.TempDir, "Content");
        Directory.CreateDirectory(Path.Combine(content, "Data"));
        File.WriteAllText(Path.Combine(content, "Data", "data.pak"), "pak");
        var vm = harness.BuildViewModel();
        vm.IcarusContentPath = content;

        vm.SaveCommand.Execute(null);

        Assert.StartsWith("Saved at", vm.SavedMessage);
        Assert.DoesNotContain("doesn't look like", vm.SavedMessage);
    }

    // ---- Refresh game data after a settings reset ----

    /// <summary>Regression: a reset settings file lost the last refresh date, so the next refresh made no Weekly Changes report though a report existed.</summary>
    [Fact]
    public async Task RefreshGameData_SettingsResetButAReportExists_ComparesWithIt()
    {
        using var harness = new Harness();
        var report = MakeReport(changedFileCount: 0);
        harness.WeeklyChangeReportStore.Save(report);
        harness.Settings.LastDataFolderUpdatedAt = null;
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(10, null);
        var vm = harness.BuildViewModel();

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.Equal(report.CurrentUpdateAt, harness.UnrealPakService.LastPreviousUpdateAt);
    }

    /// <summary>Regression: the same with no report but an old extraction still in the Data folder.</summary>
    [Fact]
    public async Task RefreshGameData_SettingsResetDataFolderOnDisk_ComparesWithIt()
    {
        using var harness = new Harness();
        Directory.CreateDirectory(Path.Combine(harness.TempDir, "Data"));
        harness.Settings.LastDataFolderUpdatedAt = null;
        harness.UnrealPakService.ExtractResultFactory = () => new UnrealPakExtractResult(10, null);
        var vm = harness.BuildViewModel();

        await vm.UpdateDataFolderCommand.ExecuteAsync(null);

        Assert.NotNull(harness.UnrealPakService.LastPreviousUpdateAt);
    }

    private sealed class Harness : IDisposable
    {
        public readonly string TempDir;
        public readonly string ValidUnrealPakExePath;
        public readonly AppSettings Settings = new();
        public readonly FakeSettingsService SettingsService;
        public readonly FakeUnrealPakService UnrealPakService = new();
        public readonly FakeWeeklyChangeReportStore WeeklyChangeReportStore = new();
        public readonly FakeUnrealPakInstaller UnrealPakInstaller = new();
        public readonly FakeSteamInstallLocator SteamInstallLocator = new();
        // Registered by default so the one-time first-launch nxm:// offer never fires from the
        // constructor here; the dedicated test below sets Registered = false.
        public readonly FakeNxmProtocolRegistrar NxmProtocolRegistrar = new() { Registered = true };
        public readonly FakeUe4ssLoaderInstallService Ue4ssLoaderInstallService = new();
        public readonly FakeUe4ssReleaseClient Ue4ssReleaseClient = new();
        public readonly FakeAppUpdateClient AppUpdateClient = new();
        public readonly FakeDialogService DialogService;
        public readonly FakeActivityLog ActivityLog = new();
        public readonly FakeGameProcessChecker GameProcessChecker;
        private readonly HttpMessageHandler _httpHandler;

        public Harness(bool dialogConfirmResult = true, HttpMessageHandler? httpHandler = null, FakeGameProcessChecker? gameProcessChecker = null)
        {
            TempDir = Path.Combine(Path.GetTempPath(), "IcarusStarlinkTests_Settings", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(TempDir);

            // A real, already-on-disk path — so EnsureUnrealPakOnLaunchAsync's own very first
            // check (UnrealPakExePath set AND File.Exists) short-circuits before any await, and
            // the constructor's fire-and-forget call never reaches its own confirm dialog.
            ValidUnrealPakExePath = Path.Combine(TempDir, "UnrealPak.exe");
            File.WriteAllText(ValidUnrealPakExePath, "stand-in");

            Settings.IcarusContentPath = Path.Combine(TempDir, "IcarusContent");
            Settings.UnrealPakExePath = ValidUnrealPakExePath;
            // Same reasoning: already "completed", so the one-time first-data-extraction offer
            // (RunFirstLaunchSetupAsync's third step) never fires from the constructor here. The
            // first-launch tests below set this back to null deliberately.
            Settings.FirstLaunchSetupCompletedAtUtc = DateTimeOffset.UtcNow;
            SettingsService = new FakeSettingsService(Settings);
            DialogService = new FakeDialogService(dialogConfirmResult);
            GameProcessChecker = gameProcessChecker ?? new FakeGameProcessChecker(false);
            _httpHandler = httpHandler ?? new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        public readonly FakeCredentialStore CredentialStore = new();
        public INexusApiClient NexusApiClient = new FakeNexusApiClient();
        public readonly FakeThemeService ThemeService = new();
        public readonly FakeCustomSkinStore CustomSkinStore = new();

        /// <summary>Where the VM looks for game crash reports; null = the real %LocalAppData% one (never reached while LastInstallAtUtc is null).</summary>
        public string? CrashesFolder;

        /// <summary>Every VM built here, taken off the app-wide messenger at Dispose: one a test left mid-job (IsUninstallingUe4ss set, say) would otherwise answer the what's-running check in later tests.</summary>
        private readonly List<SettingsViewModel> _built = [];

        public SettingsViewModel BuildViewModel()
        {
            var vm = CreateViewModel();
            _built.Add(vm);
            return vm;
        }

        private SettingsViewModel CreateViewModel() => new(
            SettingsService, UnrealPakService, WeeklyChangeReportStore,
            SteamInstallLocator, CredentialStore, NexusApiClient,
            NxmProtocolRegistrar, Ue4ssLoaderInstallService, Ue4ssReleaseClient, AppUpdateClient,
            new HttpClient(_httpHandler), ThemeService, CustomSkinStore,
            BuildImmMigrationService(),
            () => throw new InvalidOperationException("MergeInstallViewModel factory not exercised by these tests"),
            UnrealPakInstaller, ActivityLog, DialogService, GameProcessChecker,
            Path.Combine(TempDir, "Backups"), Path.Combine(TempDir, "Data"), Path.Combine(TempDir, "Logs"),
            Path.Combine(TempDir, "settings.json"), Path.Combine(TempDir, "Staged_UE4SS"),
            gameCrashesFolder: CrashesFolder, tempDirectory: TempFolder, modSetupReport: ModSetupReport)
        {
            Ue4ssServers = Ue4ssServers is { } servers ? () => servers : null,
        };

        /// <summary>Starlink's servers (name, install folder) for the UE4SS tab's "which build each has" line; null = none set up.</summary>
        public IReadOnlyList<(string Name, string InstallFolder)>? Ue4ssServers;

        /// <summary>What Export diagnostics zip writes as mod-setup.txt; null leaves the VM's default (none).</summary>
        public ModSetupReport? ModSetupReport;

        /// <summary>The VM's %TEMP% (where the updater may leave its note), so no test reads or deletes the real one.</summary>
        public string TempFolder => Path.Combine(TempDir, "Temp");

        /// <summary>
        /// SettingsViewModel takes a real, concrete ImmMigrationService (not an interface) purely
        /// to hand off to Merge &amp; Install on a successful classic-IMM migration — none of these
        /// tests exercise that flow, so every one of ITS OWN dependencies here is a throwing stub;
        /// only ICredentialStore/INexusApiClient are the same shared-shape fakes used elsewhere.
        /// </summary>
        private static ImmMigrationService BuildImmMigrationService() => new(
            new UnusedLibraryRepository(), new UnusedDaedalusCatalogClient(), new UnusedJimk72CatalogClient(),
            new FakeNexusApiClient(), new FakeCredentialStore(), new UnusedPrebuiltPakImporter(),
            new FakeSettingsService(new AppSettings()), Path.GetTempPath());

        public void Dispose()
        {
            foreach (var vm in _built)
            {
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }

            try
            {
                Directory.Delete(TempDir, recursive: true);
            }
            catch (Exception)
            {
                // Best-effort cleanup — matches this codebase's own tolerance for a stray temp
                // folder over failing an otherwise-passing test run.
            }
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeSettingsService(AppSettings settings) : ISettingsService
    {
        public AppSettings Current { get; } = settings;
        public int SaveCallCount { get; private set; }
        public bool SaveShouldSucceed { get; set; } = true;
        public string? LoadProblem { get; set; }

        public bool Save()
        {
            SaveCallCount++;
            return SaveShouldSucceed;
        }
    }

    private sealed class FakeUnrealPakService : IUnrealPakService
    {
        public int ExtractCallCount { get; private set; }
        public Func<UnrealPakExtractResult>? ExtractResultFactory { get; set; }
        public Exception? ExtractException { get; set; }
        public string? HashToReturn { get; set; } = "fake-hash";

        /// <summary>When set, an extraction waits for it (a slow one), so a second request can arrive meanwhile.</summary>
        public TaskCompletionSource? ExtractGate { get; set; }

        /// <summary>The SynchronizationContext the extraction was started under: the window's, when it ran on the UI thread.</summary>
        public SynchronizationContext? ContextAtExtract { get; private set; }

        /// <summary>The previousUpdateAt the last extraction got: null means it had nothing to compare with.</summary>
        public DateTimeOffset? LastPreviousUpdateAt { get; private set; }

        public async Task<UnrealPakExtractResult> ExtractDataPakAsync(
            string unrealPakExePath, string icarusContentPath, string outputDirectory,
            DateTimeOffset? previousUpdateAt, CancellationToken cancellationToken = default)
        {
            ContextAtExtract = SynchronizationContext.Current;
            LastPreviousUpdateAt = previousUpdateAt;
            ExtractCallCount++;
            if (ExtractGate is { } gate)
            {
                await gate.Task;
            }

            if (ExtractException is not null)
            {
                throw ExtractException;
            }

            return ExtractResultFactory!();
        }

        public Task<string?> TryGetDataPakHashAsync(string icarusContentPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(HashToReturn);

        public Task<int> CreatePakAsync(string unrealPakExePath, string stagingDirectory, string outputPakPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<IReadOnlyList<string>> ListPakContentsAsync(string unrealPakExePath, string pakFilePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<int> ExtractPakAsync(
            string unrealPakExePath, string pakFilePath, string outputDirectory,
            CancellationToken cancellationToken = default, string? filter = null) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<PakVerifyResult> VerifyPakAsync(string unrealPakExePath, string pakFilePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");
    }

    private sealed class FakeWeeklyChangeReportStore : IWeeklyChangeReportStore
    {
        public int SaveCallCount { get; private set; }
        public WeeklyChangeReport? LastSavedReport { get; private set; }
        public WeeklyChangeReport? Current { get; private set; }
        public IReadOnlyList<WeeklyChangeReport> History => Current is null ? [] : [Current];

        public void Save(WeeklyChangeReport report)
        {
            SaveCallCount++;
            LastSavedReport = report;
            Current = report;
        }

        public bool Remove(WeeklyChangeReport report)
        {
            if (!ReferenceEquals(Current, report))
            {
                return false;
            }

            Current = null;
            return true;
        }
    }

    private sealed class FakeUnrealPakInstaller : IUnrealPakInstaller
    {
        public string InstalledExePath { get; set; } = @"C:\fake\Tools\UnrealPak\Engine\Binaries\Win64\UnrealPak.exe";
        public bool PayloadAvailable { get; set; } = true;
        public int VerifyCallCount { get; private set; }
        public string? LastVerifiedExePath { get; private set; }
        public UnrealPakVerifyResult VerifyResult { get; set; } = new(UnrealPakHealth.Ok, "4.27.0", null);
        public int InstallCallCount { get; private set; }
        public string? InstallResultPath { get; set; }
        public Exception? InstallException { get; set; }

        public Task<UnrealPakVerifyResult> VerifyAsync(string exePath, CancellationToken cancellationToken = default)
        {
            VerifyCallCount++;
            LastVerifiedExePath = exePath;
            return Task.FromResult(VerifyResult);
        }

        public Task<string> InstallAsync(CancellationToken cancellationToken = default)
        {
            InstallCallCount++;
            if (InstallException is not null)
            {
                throw InstallException;
            }

            return Task.FromResult(InstallResultPath ?? InstalledExePath);
        }
    }

    private sealed class FakeSteamInstallLocator : ISteamInstallLocator
    {
        public string? ContentPathToReturn { get; set; }

        public string? FindIcarusContentPath() => ContentPathToReturn;

        public string? TryGetPersonaName(string steamId64) => null;
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _values = [];

        /// <summary>Thrown by Save when set (Credential Manager blocked by policy, say).</summary>
        public Exception? SaveException { get; set; }

        public void Save(string target, string secret)
        {
            if (SaveException is { } error)
            {
                throw error;
            }

            _values[target] = secret;
        }

        public string? Read(string target) => _values.GetValueOrDefault(target);

        public void Delete(string target) => _values.Remove(target);
    }

    /// <summary>ValidateKeyAsync returns null (as if unauthenticated) by default — enough for InitializeNexusStatusAsync's own "no stored key" early return; every other member is unreachable from these tests.</summary>
    private sealed class FakeNexusApiClient : INexusApiClient
    {
        public Task<NexusUserInfo?> ValidateKeyAsync(string apiKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<NexusUserInfo?>(null);

        public Task<IReadOnlyList<NexusDownloadLink>> GetDownloadLinksAsync(
            string apiKey, string gameDomain, int modId, int fileId, string? key, long? expires, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<NexusModInfo?> GetModInfoAsync(string apiKey, string gameDomain, int modId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<IReadOnlyList<NexusModInfo>> GetModListAsync(string apiKey, string gameDomain, NexusModList list, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<IReadOnlyList<NexusModFile>> GetModFilesAsync(string apiKey, string gameDomain, int modId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<IReadOnlyList<NexusModInfo>> SearchModsAsync(string? apiKey, string gameDomain, string searchText, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<NexusModPage> ListAllModsAsync(string? apiKey, string gameDomain, int offset, int count, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetChangelogsAsync(string apiKey, string gameDomain, int modId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<IReadOnlyList<NexusEndorsement>> GetEndorsementsAsync(string apiKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");

        public Task<NexusEndorsementStatus> SetEndorsementAsync(string apiKey, string gameDomain, int modId, string modVersion, bool endorse, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");
    }

    private sealed class FakeNxmProtocolRegistrar : INxmProtocolRegistrar
    {
        public bool Registered { get; set; }
        public int RegisterCallCount { get; private set; }

        /// <summary>The other app's command that has the links while Starlink doesn't (null = nothing has them).</summary>
        public string? OtherHandler { get; set; }

        /// <summary>The apps Starlink replaced, listed once Register ran.</summary>
        public List<NxmOtherApp> OtherAppsAfterRegister { get; set; } = [];

        public bool IsRegisteredToThisApp() => Registered;

        public string? CurrentHandlerCommand() => Registered ? "\"C:\\IcarusStarlink\\IcarusStarlink.App.exe\" \"%1\"" : OtherHandler;

        public IReadOnlyList<NxmOtherApp> OtherApps() => RegisterCallCount > 0 ? OtherAppsAfterRegister : [];

        public string? PreviousHandlerCommand() => null;

        public void Register()
        {
            RegisterCallCount++;
            Registered = true;
        }

        public void Unregister()
        {
        }
    }

    private sealed class FakeUe4ssLoaderInstallService : IUe4ssLoaderInstallService
    {
        public Ue4ssLoaderStatus StatusToReturn { get; set; } = new(false, null);
        public int InstallOrUpdateCallCount { get; private set; }
        public string? LastIcarusContentPath { get; private set; }
        public string? LastDownloadedZipPath { get; private set; }
        public List<string> LastZipEntries { get; private set; } = [];
        public string? LastBackupDirectory { get; private set; }
        public Exception? InstallOrUpdateException { get; set; }

        /// <summary>Applied to StatusToReturn after a successful InstallOrUpdateAsync — mirrors the real service actually changing what's on disk, so a test can assert RefreshUe4ssStatus picked up the change.</summary>
        public Ue4ssLoaderStatus? StatusAfterInstall { get; set; }

        /// <summary>What a successful install does to the game's files, for tests that look at them afterwards.</summary>
        public Action? OnInstall { get; set; }
        public Ue4ssLoaderStatus? StatusAfterUninstall { get; set; }
        public IReadOnlyList<string> UserAddedMods { get; set; } = [];
        public int UninstallCallCount { get; private set; }
        public Ue4ssUninstallResult UninstallResult { get; set; } = new([], "backup.zip");
        public Exception? UninstallException { get; set; }

        public Ue4ssLoaderStatus GetStatus(string icarusContentPath) => StatusToReturn;

        public Task InstallOrUpdateAsync(string icarusContentPath, string downloadedZipPath, string backupDirectory, CancellationToken cancellationToken = default)
        {
            InstallOrUpdateCallCount++;
            LastIcarusContentPath = icarusContentPath;
            LastDownloadedZipPath = downloadedZipPath;
            try
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(downloadedZipPath);
                LastZipEntries = [.. zip.Entries.Select(e => e.FullName)];
            }
            catch (Exception)
            {
                LastZipEntries = []; // not a real zip (the fake download) or a made-up path
            }

            LastBackupDirectory = backupDirectory;
            if (InstallOrUpdateException is not null)
            {
                throw InstallOrUpdateException;
            }

            OnInstall?.Invoke();
            if (StatusAfterInstall is { } status)
            {
                StatusToReturn = status;
            }

            OldLayout = null; // the real install moves an old setup into the ue4ss folder
            return Task.CompletedTask;
        }

        /// <summary>An old setup (files directly in Binaries\Win64) the game folder has; null = none.</summary>
        public Ue4ssOldLayout.Found? OldLayout { get; set; }

        public Ue4ssOldLayout.Found? FindOldLayout(string icarusContentPath) => OldLayout;

        public string? LastKnownCommit { get; private set; }
        public IReadOnlyList<string> NativeMods { get; set; } = [];

        /// <summary>What the install says moving an old setup did.</summary>
        public Ue4ssOldLayout.Outcome MovedOldSetup { get; set; } = Ue4ssOldLayout.Outcome.None;

        public async Task<Ue4ssOldLayout.Outcome> InstallOrUpdateAsync(string icarusContentPath, string downloadedZipPath, string backupDirectory, string? knownVersion, string? knownCommit, CancellationToken cancellationToken = default)
        {
            LastKnownCommit = knownCommit;
            await InstallOrUpdateAsync(icarusContentPath, downloadedZipPath, backupDirectory, cancellationToken);
            return MovedOldSetup;
        }

        public IReadOnlyList<string> ListNativeMods(string icarusContentPath) => NativeMods;

        public IReadOnlyList<string> ListUserAddedMods(string icarusContentPath) => UserAddedMods;

        public bool IsFrameworkOwned(string icarusContentPath, string modName) => false;

        public Task<Ue4ssUninstallResult> UninstallAsync(string icarusContentPath, string stagedModsDirectory, string backupDirectory, CancellationToken cancellationToken = default)
        {
            UninstallCallCount++;
            if (UninstallException is not null)
            {
                throw UninstallException;
            }

            if (StatusAfterUninstall is { } status)
            {
                StatusToReturn = status;
            }

            return Task.FromResult(UninstallResult);
        }
    }

    private sealed class FakeUe4ssReleaseClient : IUe4ssReleaseClient
    {
        public Task<Ue4ssReleaseInfo?> GetLatestStableReleaseAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Ue4ssReleaseInfo?>(null);

        public Ue4ssReleaseInfo? DevBuildToReturn { get; set; }
        public int DevBuildCallCount { get; private set; }
        public Ue4ssBuildOrder OrderToReturn { get; set; } = Ue4ssBuildOrder.Unknown;
        public (string Installed, string Candidate)? LastCompared { get; private set; }

        public Task<Ue4ssReleaseInfo?> GetLatestDevBuildAsync(CancellationToken cancellationToken = default)
        {
            DevBuildCallCount++;
            return Task.FromResult(DevBuildToReturn);
        }

        public IReadOnlyList<Ue4ssReleaseInfo> OlderBuilds { get; set; } = [];
        public int OlderBuildsCallCount { get; private set; }

        public Task<IReadOnlyList<Ue4ssReleaseInfo>> GetOlderBuildsAsync(CancellationToken cancellationToken = default)
        {
            OlderBuildsCallCount++;
            return Task.FromResult(OlderBuilds);
        }

        public Task<Ue4ssBuildOrder> CompareBuildsAsync(string installedCommit, string candidateCommit, CancellationToken cancellationToken = default)
        {
            LastCompared = (installedCommit, candidateCommit);
            return Task.FromResult(Ue4ssBuild.SameCommit(installedCommit, candidateCommit) ? Ue4ssBuildOrder.Same : OrderToReturn);
        }
    }

    private sealed class FakeAppUpdateClient : IAppUpdateClient
    {
        public AppUpdateRelease? ReleaseToReturn { get; set; }
        public int LatestReleaseCalls { get; private set; }

        /// <summary>When set, the stable lookup answers only once this is completed (a slow GitHub).</summary>
        public TaskCompletionSource<AppUpdateRelease?>? StableGate { get; set; }

        public AppUpdateRelease? BetaToReturn { get; set; }

        /// <summary>When set, the beta lookup answers only once this is completed.</summary>
        public TaskCompletionSource<AppUpdateRelease?>? BetaGate { get; set; }

        public Task<AppUpdateRelease?> GetLatestReleaseAsync(CancellationToken cancellationToken = default)
        {
            LatestReleaseCalls++;
            return StableGate?.Task ?? Task.FromResult(ReleaseToReturn);
        }

        public Task<AppUpdateRelease?> GetLatestBetaReleaseAsync(CancellationToken cancellationToken = default) =>
            BetaGate?.Task ?? Task.FromResult(BetaToReturn);

        /// <summary>What one version's release lookup answers (null = offline or no such release).</summary>
        public AppUpdateRelease? VersionReleaseToReturn { get; set; }

        /// <summary>Every version asked for through GetReleaseAsync, in order.</summary>
        public List<string> VersionsAskedFor { get; } = [];

        public Task<AppUpdateRelease?> GetReleaseAsync(string version, CancellationToken cancellationToken = default)
        {
            VersionsAskedFor.Add(version);
            return Task.FromResult(VersionReleaseToReturn);
        }

        public Task DownloadAssetAsync(AppUpdateRelease release, string destinationPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");
    }

    private sealed class FakeThemeService : IThemeService
    {
        public IReadOnlyList<string> AvailableThemes => [];

        /// <summary>What every theme's colours are (the skin editor gets one box per token here).</summary>
        public Dictionary<string, string> Colors { get; set; } = [];

        public void ApplyTheme(string themeName)
        {
        }

        public IReadOnlyDictionary<string, string> GetThemeColors(string themeName) => Colors;
    }

    private sealed class FakeCustomSkinStore : ICustomSkinStore
    {
        public string FilePath => "fake-skin.json";

        public CustomSkin? SkinToReturn { get; set; }

        /// <summary>Why the skin file couldn't be used, as the real store says it; null = it loaded.</summary>
        public string? ProblemToReturn { get; set; }

        public CustomSkin? Load() => SkinToReturn;

        public CustomSkin? Load(out string? problem)
        {
            problem = ProblemToReturn;
            return ProblemToReturn is null ? SkinToReturn : new CustomSkin();
        }

        public void Save(CustomSkin skin)
        {
        }
    }

    private sealed class FakeActivityLog : IActivityLog
    {
        public ObservableCollection<ActivityEntry> Entries { get; } = [];

        public void Log(string message, ActivityEntryKind kind = ActivityEntryKind.Info) =>
            Entries.Insert(0, new ActivityEntry(message, kind, DateTimeOffset.Now));
    }

    /// <summary>Same shape as SavesViewModelTests' own FakeGameProcessChecker — returns each answer in responses in order, then repeats the last one, so a test can say "not running at the first check, running by the late one".</summary>
    private sealed class FakeGameProcessChecker(params bool[] responses) : IGameProcessChecker
    {
        private int _index;

        public int CallCount { get; private set; }

        public bool IsRunning()
        {
            CallCount++;
            if (responses.Length == 0)
            {
                return false;
            }

            var value = responses[Math.Min(_index, responses.Length - 1)];
            _index++;
            return value;
        }
    }

    /// <summary>Same shape as SavesViewModelTests' own FakeDialogService — copied deliberately rather than reinvented.</summary>
    private sealed class FakeDialogService(bool confirmResult) : IDialogService
    {
        public int ConfirmCallCount { get; private set; }
        public string? LastConfirmMessage { get; private set; }
        public string? LastConfirmTitle { get; private set; }

        /// <summary>What PickFile answers (null = cancelled).</summary>
        public string? FileToPick { get; set; }

        public string? PickFile(string title, string filter, string? initialDirectory = null) => FileToPick;

        /// <summary>What PickSaveFile answers (null = cancelled).</summary>
        public string? SaveFileToPick { get; set; }

        public string? PickSaveFile(string title, string filter, string defaultFileName, string? initialDirectory = null) => SaveFileToPick;

        /// <summary>What PickFolder answers (null = cancelled).</summary>
        public string? FolderToPick { get; set; }

        public string? PickFolder(string title, string? initialDirectory = null) => FolderToPick;

        /// <summary>Runs while a question is "open", as a real modal pumps messages (e.g. the user opens Settings).</summary>
        public Action? WhileConfirmOpen { get; set; }

        public bool Confirm(string message, string title, ThemedConfirmSeverity severity)
        {
            ConfirmCallCount++;
            LastConfirmMessage = message;
            LastConfirmTitle = title;
            WhileConfirmOpen?.Invoke();
            return confirmResult;
        }

        public RenamePromptResult PromptRename(
            string currentName,
            string description = "",
            string? resetValue = null,
            string resetLabel = "",
            string resetTooltip = "",
            string title = "",
            string fieldLabel = "") => new(true, null);
    }

    // --- Throwing stubs that exist only so a real ImmMigrationService can be constructed for
    //     SettingsViewModel's own constructor — none of these are exercised by any test here. ---

    private sealed class UnusedLibraryRepository : ILibraryRepository
    {
        public IReadOnlyList<LibraryEntry> GetAll() => throw new NotSupportedException("not exercised by these tests");
        public IReadOnlyList<string> UnreadableFolders => throw new NotSupportedException("not exercised by these tests");
        public IReadOnlyList<LibraryEntry> Search(string query) => throw new NotSupportedException("not exercised by these tests");
        public LibraryEntry Import(string sourcePath, string? source = null, int? nexusModId = null, string? catalogEntryId = null) => throw new NotSupportedException("not exercised by these tests");
        public LibraryEntry ImportPaks(IReadOnlyList<string> pakFilePaths, string name, string? source = null, int? nexusModId = null, string? catalogEntryId = null) => throw new NotSupportedException("Not exercised by these tests.");
        public LibraryEntry ImportPak(string pakFilePath, string? source = null, int? nexusModId = null, string? catalogEntryId = null, string? mergedPackProfileName = null) => throw new NotSupportedException("not exercised by these tests");
        public void SetNexusMetadata(string folderName, string? name, string? author, string? description, string? version) => throw new NotSupportedException("not exercised by these tests");
        public void Refresh() => throw new NotSupportedException("not exercised by these tests");
        public void Delete(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public void UpdateMetadata(string folderName, bool isPinned, bool isFavorite, string notes) => throw new NotSupportedException("not exercised by these tests");
        public void MarkLocallyEdited(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public void MarkConvertedFromPrebuiltPak(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public void SetDisplayNameOverride(string folderName, string? displayName) => throw new NotSupportedException("not exercised by these tests");
        public void LinkToNexus(string folderName, int nexusModId) => throw new NotSupportedException("not exercised by these tests");
        public void SetCatalogEntry(string folderName, string catalogEntryId) => throw new NotSupportedException("not exercised by these tests");
        public string BackupMod(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public bool HasModBackup(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public bool RestoreLatestModBackup(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public string? TryGetLatestModBackupPath(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public LibraryEntry CreateBlankMod(string name, string author, ModTemplate template = ModTemplate.Blank, string? version = null) => throw new NotSupportedException("not exercised by these tests");
        public IReadOnlyList<string> ListAssetPaths(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public IReadOnlyList<string> ListAssetPaths(string folderName, IReadOnlyList<string> precomputedFiles) => throw new NotSupportedException("not exercised by these tests");
        public byte[] ReadAssetContent(string folderName, string relativePath) => throw new NotSupportedException("not exercised by these tests");
        public string? ReadReadme(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public string? ReadReadme(string folderName, IReadOnlyList<string> precomputedFiles) => throw new NotSupportedException("not exercised by these tests");
        public IReadOnlyList<string> ListFolderFiles(string folderName) => throw new NotSupportedException("not exercised by these tests");
        public string GetFolderPath(string folderName) => throw new NotSupportedException("not exercised by these tests");
    }

    private sealed class UnusedDaedalusCatalogClient : IDaedalusCatalogClient
    {
        public Task<IReadOnlyList<CatalogEntry>> FetchAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");
    }

    private sealed class UnusedJimk72CatalogClient : IJimk72CatalogClient
    {
        public Task<IReadOnlyList<CatalogEntry>> FetchAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");
    }

    private sealed class UnusedPrebuiltPakImporter : IPrebuiltPakImporter
    {
        public Task<LibraryEntry> ImportAsync(
            string pakFilePath, string dataFolder, string? unrealPakExePath,
            string? source = null, int? nexusModId = null, string? catalogEntryId = null,
            string? name = null, string? author = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("not exercised by these tests");
    }
}
