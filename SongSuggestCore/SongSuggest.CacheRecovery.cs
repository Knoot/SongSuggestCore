using System;
using System.Collections.Generic;
using System.IO;
using FileHandling;
using LinkedData;
using Newtonsoft.Json;

namespace SongSuggestNS
{
    public partial class SongSuggest
    {
        private Exception beatLeaderStartupUpdateError;
        public void EnsureBeatLeaderCache() => EnsureBeatLeaderCache(snapshotAlreadyChecked: false);

        private void EnsureBeatLeaderCache(bool snapshotAlreadyChecked)
        {
            status = "Checking BeatLeader cache integrity";
            if (snapshotAlreadyChecked ? BeatLeaderData.Manifest != null : BeatLeaderData.Load()) return;
            try
            {
                if (beatLeaderStartupUpdateError != null) throw beatLeaderStartupUpdateError;
                status = "Restoring BeatLeader data";
                BeatLeaderData.Refresh(force: false, snapshotAlreadyChecked: snapshotAlreadyChecked);
            }
            catch (Exception ex)
            { throw new IOException("Cannot restore BeatLeaderData. Check the connection and retry loading.", ex); }
        }

        private void WaitForBeatLeaderStartupCheck(System.Diagnostics.Stopwatch startupTimer)
        {
            var remaining = CoreSettings.BeatLeaderStartupCheckDelay - startupTimer.Elapsed;
            while (remaining > TimeSpan.Zero)
            {
                status = $"BeatLeader check in {Math.Ceiling(remaining.TotalSeconds):0}s";
                System.Threading.Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(1000, remaining.TotalMilliseconds)));
                remaining = CoreSettings.BeatLeaderStartupCheckDelay - startupTimer.Elapsed;
            }
        }
    }
}
