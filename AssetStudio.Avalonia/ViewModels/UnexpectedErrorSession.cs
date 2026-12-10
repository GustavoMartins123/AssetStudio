using System;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class UnexpectedErrorSession
    {
        private readonly Func<UnexpectedErrorViewModel, bool> _openWindow;
        private readonly Action _activateWindow;

        public UnexpectedErrorSession(
            UnexpectedErrorViewModel errors,
            Func<UnexpectedErrorViewModel, bool> openWindow,
            Action activateWindow)
        {
            Errors = errors ?? throw new ArgumentNullException(nameof(errors));
            _openWindow = openWindow ?? throw new ArgumentNullException(nameof(openWindow));
            _activateWindow = activateWindow ?? throw new ArgumentNullException(nameof(activateWindow));
            Errors.ShowReportRequested += ShowReport;
        }

        public UnexpectedErrorViewModel Errors { get; }

        public bool IsWindowOpen { get; private set; }

        public bool WasClosedByUser { get; private set; }

        public void Report(UnexpectedErrorEntry entry, string? logPath)
        {
            Errors.AddError(entry, logPath);
            if (!IsWindowOpen && !WasClosedByUser)
            {
                IsWindowOpen = _openWindow(Errors);
            }
        }

        public void ShowReport()
        {
            if (!Errors.HasErrors)
            {
                return;
            }

            if (IsWindowOpen)
            {
                _activateWindow();
                return;
            }

            IsWindowOpen = _openWindow(Errors);
        }

        public void WindowClosed(bool closedByUser)
        {
            IsWindowOpen = false;
            if (closedByUser)
            {
                WasClosedByUser = true;
            }
        }
    }
}
