using System;
using System.IO;
using System.Text.RegularExpressions;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class CrashLogWriterTests : IDisposable
    {
        private const string FullReportHeader = "AssetStudio Avalonia crash report";

        private readonly string workDirectory = Path.Combine(Path.GetTempPath(), "AssetStudioCrashLogTests", Guid.NewGuid().ToString("N"));
        private DateTime now = new(2026, 12, 10, 10, 0, 0);

        public void Dispose()
        {
            try
            {
                Directory.Delete(workDirectory, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
        }

        [Fact]
        public void RepeatedErrorIsWrittenInFullOnlyTheFirstTime()
        {
            var logPath = Path.Combine(workDirectory, "crash.log");
            var writer = CreateWriter(logPath);

            Assert.Equal(logPath, writer.Write("Dispatcher unhandled exception", Thrown("same failure")));
            now = now.AddSeconds(5);
            Assert.Equal(logPath, writer.Write("Dispatcher unhandled exception", Thrown("same failure")));
            now = now.AddSeconds(5);
            Assert.Equal(logPath, writer.Write("Dispatcher unhandled exception", Thrown("same failure")));

            var log = File.ReadAllText(logPath);
            Assert.Equal(1, Count(log, FullReportHeader));
            Assert.Contains("Created at: 2026-12-10 10:00:00", log, StringComparison.Ordinal);
            Assert.Contains(
                "2026-12-10 10:00:05 Dispatcher unhandled exception repeated (occurrence 2, full details logged at 2026-12-10 10:00:00): System.InvalidOperationException: same failure",
                log,
                StringComparison.Ordinal);
            Assert.Contains(
                "2026-12-10 10:00:10 Dispatcher unhandled exception repeated (occurrence 3, full details logged at 2026-12-10 10:00:00): System.InvalidOperationException: same failure",
                log,
                StringComparison.Ordinal);
        }

        [Fact]
        public void ThousandRepeatsOfOneErrorStayFarSmallerThanThousandFullReports()
        {
            var logPath = Path.Combine(workDirectory, "crash.log");
            var writer = CreateWriter(logPath);
            var details = Thrown("same failure").ToString();

            for (var i = 0; i < 1000; i++)
            {
                writer.Write("Dispatcher unhandled exception", Thrown("same failure"));
            }

            var log = File.ReadAllText(logPath);
            Assert.Equal(1, Count(log, FullReportHeader));
            Assert.Equal(1, Count(log, details));
            Assert.Equal(999, Count(log, " repeated (occurrence "));
        }

        [Fact]
        public void DifferentErrorsAreEachWrittenInFull()
        {
            var logPath = Path.Combine(workDirectory, "crash.log");
            var writer = CreateWriter(logPath);

            writer.Write("Dispatcher unhandled exception", Thrown("first failure"));
            writer.Write("Dispatcher unhandled exception", Thrown("second failure"));
            writer.Write("Unobserved task exception", Thrown("first failure"));
            writer.Write("Dispatcher unhandled exception", Thrown("first failure"));

            var log = File.ReadAllText(logPath);
            Assert.Equal(3, Count(log, FullReportHeader));
            Assert.Equal(1, Count(log, " repeated (occurrence "));
            Assert.Contains("Dispatcher unhandled exception repeated (occurrence 2", log, StringComparison.Ordinal);
        }

        [Fact]
        public void RepeatLineKeepsOnlyTheFirstLineOfALongMessage()
        {
            var logPath = Path.Combine(workDirectory, "crash.log");
            var writer = CreateWriter(logPath);
            var message = new string('x', CrashLogWriter.MaxRepeatSummaryLength * 2) + Environment.NewLine + "second line";

            writer.Write("Dispatcher unhandled exception", Thrown(message));
            writer.Write("Dispatcher unhandled exception", Thrown(message));

            var lines = File.ReadAllLines(logPath);
            var repeatLine = Assert.Single(lines, line => line.Contains(" repeated (occurrence 2", StringComparison.Ordinal));
            var summary = repeatLine[(repeatLine.IndexOf("): ", StringComparison.Ordinal) + 3)..];
            Assert.Equal(CrashLogWriter.MaxRepeatSummaryLength + 3, summary.Length);
            Assert.EndsWith("...", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("second line", repeatLine, StringComparison.Ordinal);
        }

        [Fact]
        public void ErrorsBeyondTheRememberedLimitAreStillWrittenInFull()
        {
            var logPath = Path.Combine(workDirectory, "crash.log");
            var writer = CreateWriter(logPath);
            for (var i = 0; i < CrashLogWriter.MaxRememberedErrors; i++)
            {
                writer.Write("Dispatcher unhandled exception", Thrown($"failure {i}"));
            }

            writer.Write("Dispatcher unhandled exception", Thrown("one more failure"));
            writer.Write("Dispatcher unhandled exception", Thrown("one more failure"));
            writer.Write("Dispatcher unhandled exception", Thrown("failure 0"));

            var log = File.ReadAllText(logPath);
            Assert.Equal(CrashLogWriter.MaxRememberedErrors + 2, Count(log, FullReportHeader));
            Assert.Equal(1, Count(log, " repeated (occurrence "));
        }

        [Fact]
        public void WritesToTheNextLocationWhenTheFirstCannotBeWritten()
        {
            var blockedPath = Path.Combine(workDirectory, "blocked");
            Directory.CreateDirectory(blockedPath);
            var fallbackPath = Path.Combine(workDirectory, "fallback", "crash.log");
            var writer = new CrashLogWriter(new[] { blockedPath, fallbackPath }, () => now);

            var written = writer.Write("Dispatcher unhandled exception", Thrown("failure"));

            Assert.Equal(fallbackPath, written);
            Assert.Contains(FullReportHeader, File.ReadAllText(fallbackPath), StringComparison.Ordinal);
        }

        [Fact]
        public void MissingExceptionIsWrittenAndRepeatedLikeAnyOtherError()
        {
            var logPath = Path.Combine(workDirectory, "crash.log");
            var writer = CreateWriter(logPath);

            writer.Write("Unhandled exception", exception: null);
            writer.Write("Unhandled exception", exception: null);

            var log = File.ReadAllText(logPath);
            Assert.Equal(1, Count(log, FullReportHeader));
            Assert.Contains("Unhandled exception repeated (occurrence 2, full details logged at 2026-12-10 10:00:00): No managed exception object was available.", log, StringComparison.Ordinal);
        }

        private CrashLogWriter CreateWriter(string logPath)
        {
            return new CrashLogWriter(new[] { logPath }, () => now);
        }

        private static Exception Thrown(string message)
        {
            try
            {
                throw new InvalidOperationException(message);
            }
            catch (InvalidOperationException ex)
            {
                return ex;
            }
        }

        private static int Count(string text, string value)
        {
            return Regex.Matches(text, Regex.Escape(value)).Count;
        }
    }
}
