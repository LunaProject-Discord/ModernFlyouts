using ModernFlyouts.Core.Utilities;
using System;
using Xunit;

namespace ModernFlyouts.Core.Tests
{
    public class CrashRestartPolicyTests
    {
        [Theory]
        [InlineData(0xC0000005u)] // access violation
        [InlineData(0xC0000409u)] // fail fast
        [InlineData(0xC000027Bu)] // XAML stowed exception
        [InlineData(0xE0434352u)] // unhandled .NET exception
        [InlineData(0x80131506u)] // .NET runtime internal error
        public void CrashCodesRestart(uint exitCode)
        {
            Assert.True(CrashRestartPolicy.ShouldRestart(exitCode, 0));
        }

        [Theory]
        [InlineData(0u)]          // normal exit
        [InlineData(1u)]          // Task Manager, taskkill /f
        [InlineData(0xFFFFFFFFu)] // Process.Kill, Stop-Process
        [InlineData(0x40010004u)] // ended by the system at sign-out
        public void DeliberateExitsStayClosed(uint exitCode)
        {
            Assert.False(CrashRestartPolicy.ShouldRestart(exitCode, 0));
        }

        [Fact]
        public void RepeatedQuickCrashesStopTheRestarts()
        {
            int crashes = 0;
            int restarts = 0;
            while (restarts < 10)
            {
                crashes = CrashRestartPolicy.CountQuickCrashes(crashes, TimeSpan.FromSeconds(5));
                if (!CrashRestartPolicy.ShouldRestart(0xC0000005, crashes))
                {
                    break;
                }
                restarts++;
            }

            Assert.Equal(CrashRestartPolicy.MaxQuickCrashes - 1, restarts);
        }

        [Fact]
        public void LongUptimeResetsTheCount()
        {
            Assert.Equal(0, CrashRestartPolicy.CountQuickCrashes(2, TimeSpan.FromMinutes(5)));
        }
    }
}
