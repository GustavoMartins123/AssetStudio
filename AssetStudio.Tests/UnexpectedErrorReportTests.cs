using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests
{
    public class UnexpectedErrorReportTests
    {
        private static readonly UnexpectedErrorEnvironment TestEnvironment =
            new("9.9.9-dev+abc1234", "Test OS 1.0", "X64", ".NET 10.0.0");

        private static readonly string[] TestNames = { "someone" };

        [Theory]
        [InlineData(
            @"Could not find file 'C:\Users\someone\Games\My Game\level2'.",
            "Could not find file 'level2'.")]
        [InlineData(
            "Could not find file \"D:\\Library\\Some Game\\data.unity3d\".",
            "Could not find file \"data.unity3d\".")]
        [InlineData(
            @"Failed to read G:\Games\Collection\Some Game\sharedassets0.assets while loading",
            "Failed to read sharedassets0.assets while loading")]
        [InlineData(
            @"   at Demo.Loader.Read() in D:\build\src\My Project\Loader.cs:line 42",
            "   at Demo.Loader.Read() in Loader.cs:line 42")]
        [InlineData(
            "Could not open /home/someone/games/demo/globalgamemanagers.",
            "Could not open globalgamemanagers.")]
        [InlineData(
            @"Access to \\fileserver\share\folder\resources.assets denied",
            "Access to resources.assets denied")]
        [InlineData(
            "Opening C:/Users/someone/Documents/export/scene.glb failed",
            "Opening scene.glb failed")]
        [InlineData(
            @"Copied C:\a\one.txt to E:\b\two.txt",
            "Copied one.txt to two.txt")]
        [InlineData(
            @"Bundle (C:\Data\Some Folder (x86)\level0) is truncated",
            "Bundle (level0) is truncated")]
        public void RemovePersonalPaths_KeepsOnlyTheFileNameOfEveryFullPath(string input, string expected)
        {
            Assert.Equal(expected, UnexpectedErrorReport.RemovePersonalPaths(input, TestNames));
        }

        [Theory]
        [InlineData("See https://github.com/owner/repo/issues/12 for details.")]
        [InlineData("Read 12/09/2026 and/or 3/4 of the blocks")]
        [InlineData(@"Relative path Assets\Textures\stone.png is missing")]
        [InlineData("Value at offset 0x1F:0x20 is invalid")]
        public void RemovePersonalPaths_LeavesTextWithoutFullPathsUnchanged(string input)
        {
            Assert.Equal(input, UnexpectedErrorReport.RemovePersonalPaths(input, TestNames));
        }

        [Fact]
        public void RemovePersonalPaths_HidesTheUserNameEvenOutsidePaths()
        {
            var input = @"Profile C:\Users\someone is locked by Someone; someoneelse is fine";

            var result = UnexpectedErrorReport.RemovePersonalPaths(input, TestNames);

            Assert.Equal("Profile <user> is locked by <user>; someoneelse is fine", result);
        }

        [Fact]
        public void RemovePersonalPaths_IgnoresNamesShorterThanThreeCharacters()
        {
            var input = "me and my tools";

            var result = UnexpectedErrorReport.RemovePersonalPaths(input, new[] { "me" });

            Assert.Equal(input, result);
        }

        [Fact]
        public void Build_IncludesVersionSystemTimeSourceAndDetails()
        {
            var entries = new List<UnexpectedErrorEntry>
            {
                new(new DateTime(2026, 12, 9, 22, 14, 3), "Dispatcher unhandled exception", "System.InvalidOperationException: first"),
                new(new DateTime(2026, 12, 9, 22, 14, 5), "Dispatcher unhandled exception", "System.NullReferenceException: second")
            };

            var report = UnexpectedErrorReport.Build(TestEnvironment, entries, omittedCount: 0, removePersonalPaths: false, TestNames);

            Assert.StartsWith("AssetStudio error report", report, StringComparison.Ordinal);
            Assert.Contains("Version: 9.9.9-dev+abc1234", report, StringComparison.Ordinal);
            Assert.Contains("System: Test OS 1.0 (X64)", report, StringComparison.Ordinal);
            Assert.Contains("Runtime: .NET 10.0.0", report, StringComparison.Ordinal);
            Assert.Contains("Error 1 of 2", report, StringComparison.Ordinal);
            Assert.Contains("Time: 2026-12-09 22:14:03", report, StringComparison.Ordinal);
            Assert.Contains("Source: Dispatcher unhandled exception", report, StringComparison.Ordinal);
            Assert.Contains("System.InvalidOperationException: first", report, StringComparison.Ordinal);
            Assert.Contains("Error 2 of 2", report, StringComparison.Ordinal);
            Assert.Contains("System.NullReferenceException: second", report, StringComparison.Ordinal);
            Assert.DoesNotContain("not included here", report, StringComparison.Ordinal);
        }

        [Fact]
        public void Build_StatesHowManyErrorsWereLeftOut()
        {
            var entries = new List<UnexpectedErrorEntry>
            {
                new(new DateTime(2026, 12, 9, 22, 14, 3), "Dispatcher unhandled exception", "System.Exception: listed")
            };

            var report = UnexpectedErrorReport.Build(TestEnvironment, entries, omittedCount: 3, removePersonalPaths: false, TestNames);

            Assert.Contains("Error 1 of 4", report, StringComparison.Ordinal);
            Assert.Contains("3 more errors were written to the crash log and are not included here.", report, StringComparison.Ordinal);
        }

        [Fact]
        public void ViewModel_RemovesPersonalPathsByDefaultAndShowsThemWhenUnchecked()
        {
            var vm = CreateViewModel();
            vm.AddError(CreateEntry(@"System.IO.IOException: C:\Users\someone\Games\Demo\level2 is locked"), @"C:\Logs\crash.log");

            Assert.True(vm.RemovePersonalPaths);
            Assert.Contains("System.IO.IOException: level2 is locked", vm.ReportText, StringComparison.Ordinal);
            Assert.DoesNotContain("someone", vm.ReportText, StringComparison.OrdinalIgnoreCase);

            vm.RemovePersonalPaths = false;

            Assert.Contains(@"C:\Users\someone\Games\Demo\level2", vm.ReportText, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ViewModel_CopyReportCopiesExactlyTheTextShown()
        {
            var vm = CreateViewModel();
            vm.AddError(CreateEntry(@"System.Exception: D:\Private\Folder\file.bin"), logPath: null);
            string? copied = null;
            vm.CopyToClipboardAsync = text =>
            {
                copied = text;
                return Task.CompletedTask;
            };

            await vm.CopyReportAsync();
            Assert.Equal(vm.ReportText, copied);
            Assert.DoesNotContain("Private", copied, StringComparison.Ordinal);

            vm.RemovePersonalPaths = false;
            await vm.CopyReportAsync();
            Assert.Equal(vm.ReportText, copied);
            Assert.Contains(@"D:\Private\Folder\file.bin", copied, StringComparison.Ordinal);
        }

        [Fact]
        public void ViewModel_OpenLogOpensTheCrashLogPath()
        {
            var vm = CreateViewModel();
            string? opened = null;
            vm.OpenFile = path => opened = path;

            Assert.False(vm.HasLogPath);
            Assert.False(vm.OpenLogCommand.CanExecute(null));

            vm.AddError(CreateEntry("System.Exception: boom"), @"C:\Logs\crash.log");

            Assert.True(vm.HasLogPath);
            Assert.True(vm.OpenLogCommand.CanExecute(null));
            vm.OpenLogCommand.Execute(null);
            Assert.Equal(@"C:\Logs\crash.log", opened);
        }

        [Fact]
        public void ViewModel_SummarySaysWhenTheCrashLogCouldNotBeWritten()
        {
            var vm = CreateViewModel();
            vm.AddError(CreateEntry("System.Exception: boom"), logPath: null);

            Assert.False(vm.HasLogPath);
            Assert.Contains("could not be written", vm.Summary, StringComparison.Ordinal);
        }

        [Fact]
        public void ViewModel_GroupsRepeatedErrorsAndListsOnlyTheFirstTwenty()
        {
            var vm = CreateViewModel();
            for (var i = 1; i <= UnexpectedErrorViewModel.MaxListedErrors + 5; i++)
            {
                vm.AddError(CreateEntry($"System.Exception: error number {i}."), @"C:\Logs\crash.log");
            }

            Assert.Equal(UnexpectedErrorViewModel.MaxListedErrors + 5, vm.ErrorCount);
            Assert.Equal($"Unexpected errors ({UnexpectedErrorViewModel.MaxListedErrors + 5})", vm.Title);
            Assert.Contains($"error number {UnexpectedErrorViewModel.MaxListedErrors}.", vm.ReportText, StringComparison.Ordinal);
            Assert.DoesNotContain($"error number {UnexpectedErrorViewModel.MaxListedErrors + 1}.", vm.ReportText, StringComparison.Ordinal);
            Assert.Contains("5 more errors were written to the crash log and are not included here.", vm.ReportText, StringComparison.Ordinal);
        }

        [Fact]
        public void ViewModel_CloseRequestsTheWindowToClose()
        {
            var vm = CreateViewModel();
            var closeRequested = false;
            vm.RequestClose += () => closeRequested = true;

            vm.CloseCommand.Execute(null);

            Assert.True(closeRequested);
        }

        private static UnexpectedErrorViewModel CreateViewModel()
        {
            return new UnexpectedErrorViewModel(TestEnvironment, TestNames);
        }

        private static UnexpectedErrorEntry CreateEntry(string details)
        {
            return new UnexpectedErrorEntry(new DateTime(2026, 12, 9, 22, 14, 3), "Dispatcher unhandled exception", details);
        }
    }
}
