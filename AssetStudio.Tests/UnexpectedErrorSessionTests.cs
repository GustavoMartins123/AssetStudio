using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests
{
    public class UnexpectedErrorSessionTests
    {
        private static readonly UnexpectedErrorEnvironment TestEnvironment =
            new("9.9.9-dev+abc1234", "Test OS 1.0", "X64", ".NET 10.0.0");

        private int windowsOpened;
        private int windowsActivated;
        private bool windowCanOpen = true;

        [Fact]
        public void FirstErrorOpensOneWindowAndLaterErrorsJoinIt()
        {
            var session = CreateSession();

            for (var i = 0; i < 1000; i++)
            {
                session.Report(CreateEntry(), logPath: null);
            }

            Assert.Equal(1, windowsOpened);
            Assert.True(session.IsWindowOpen);
            Assert.Equal(1000, session.Errors.ErrorCount);
        }

        [Fact]
        public void WindowClosedByTheUserDoesNotReopenOnNewErrors()
        {
            var session = CreateSession();
            session.Report(CreateEntry(), logPath: null);

            session.WindowClosed(closedByUser: true);
            for (var i = 0; i < 1000; i++)
            {
                session.Report(CreateEntry(), logPath: null);
            }

            Assert.Equal(1, windowsOpened);
            Assert.False(session.IsWindowOpen);
            Assert.Equal(1001, session.Errors.ErrorCount);
            Assert.Equal("1001 unexpected errors", session.Errors.StatusText);
        }

        [Fact]
        public void StatusCounterReopensTheWindowAfterTheUserClosedIt()
        {
            var session = CreateSession();
            session.Report(CreateEntry(), logPath: null);
            session.WindowClosed(closedByUser: true);
            session.Report(CreateEntry(), logPath: null);

            session.Errors.ShowReportCommand.Execute(null);

            Assert.Equal(2, windowsOpened);
            Assert.True(session.IsWindowOpen);

            session.Report(CreateEntry(), logPath: null);

            Assert.Equal(2, windowsOpened);
            Assert.Equal(3, session.Errors.ErrorCount);
        }

        [Fact]
        public void StatusCounterBringsAnOpenWindowForwardInsteadOfOpeningAnother()
        {
            var session = CreateSession();
            session.Report(CreateEntry(), logPath: null);

            session.Errors.ShowReportCommand.Execute(null);

            Assert.Equal(1, windowsOpened);
            Assert.Equal(1, windowsActivated);
        }

        [Fact]
        public void WindowClosedAlongWithItsOwnerOpensAgainOnTheNextError()
        {
            var session = CreateSession();
            session.Report(CreateEntry(), logPath: null);

            session.WindowClosed(closedByUser: false);
            session.Report(CreateEntry(), logPath: null);

            Assert.Equal(2, windowsOpened);
            Assert.True(session.IsWindowOpen);
        }

        [Fact]
        public void WindowThatCouldNotOpenIsTriedAgainOnTheNextError()
        {
            var session = CreateSession();
            windowCanOpen = false;
            session.Report(CreateEntry(), logPath: null);

            Assert.False(session.IsWindowOpen);

            windowCanOpen = true;
            session.Report(CreateEntry(), logPath: null);

            Assert.Equal(2, windowsOpened);
            Assert.True(session.IsWindowOpen);
        }

        [Fact]
        public void ShowReportWithoutErrorsOpensNothing()
        {
            var session = CreateSession();

            session.ShowReport();

            Assert.Equal(0, windowsOpened);
            Assert.False(session.IsWindowOpen);
        }

        private UnexpectedErrorSession CreateSession()
        {
            return new UnexpectedErrorSession(
                new UnexpectedErrorViewModel(TestEnvironment, Array.Empty<string>()),
                _ =>
                {
                    windowsOpened++;
                    return windowCanOpen;
                },
                () => windowsActivated++);
        }

        private static UnexpectedErrorEntry CreateEntry()
        {
            return new UnexpectedErrorEntry(new DateTime(2026, 12, 10, 10, 0, 0), "Dispatcher unhandled exception", "System.Exception: boom");
        }
    }
}
