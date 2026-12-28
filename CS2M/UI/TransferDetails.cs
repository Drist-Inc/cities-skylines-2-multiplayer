using Colossal.UI.Binding;
using CS2M.API.Networking;
using CS2M.Networking;
using CS2M.Systems;

namespace CS2M.UI
{
    public partial class UISystem
    {
        private ValueBinding<TransferDetails> _transferDetails;
        private readonly TransferTimings _timings = new();

        private void RegisterTransferDetails()
        {
            AddBinding(_transferDetails = new ValueBinding<TransferDetails>(Mod.Name, "TransferDetails",
                new TransferDetails(_timings), new ValueWriter<TransferDetails>()));
        }

        private void TickTransferDetails()
        {
            var player = NetworkInterface.Instance.LocalPlayer;
            bool waiting = player.Resync.Stage == ResyncStage.Waiting;
            if (_timings.Phase == TransferPhase.Idle && !waiting) return;
            long now = player.NowMs;
            if (player.PlayerStatus == PlayerStatus.PLAYING)
            {
                bool paused = _timings.Phase == TransferPhase.Simulation &&
                              (player.WaitingForEdits || World.GetExistingSystemManaged<SimulationSyncSystem>()?.JoinPaused == true);
                _timings.Playing(now, waiting, paused);
            }
            PublishTransferDetails(now);
        }

        private void PublishTransferDetails(long now)
        {
            var details = _transferDetails.value;
            if (details.Phase == _timings.Phase && (details.Phase == TransferPhase.Idle ||
                details.Phase == TransferPhase.Summary || now - details.Now < 100)) return;
            details.Phase = _timings.Phase;
            details.Now = now;
            if (details.Phase == TransferPhase.Simulation)
            {
                var player = NetworkInterface.Instance.LocalPlayer;
                details.EditsTotal = player.JoinTargetRevision - player.JoinStartRevision;
                details.EditsDone = System.Math.Min(details.EditsTotal,
                    System.Math.Max(0, player.Construction.AppliedThrough - player.JoinStartRevision));
            }
            else details.EditsDone = details.EditsTotal = 0;
            if (details.Phase == TransferPhase.Network)
            {
                _timings.Sample(now);
                _downloadSpeed.Update(_timings.PayloadRate);
            }
            if (details.Phase == TransferPhase.Summary)
            {
                Log.Info($"[WorldTransfer] ready host={_timings.Elapsed(TransferPhase.Host, now)}ms " +
                         $"cache={_timings.Elapsed(TransferPhase.Cache, now)}ms reused={_timings.CachedBytes} " +
                         $"network={_timings.Elapsed(TransferPhase.Network, now)}ms payload={_timings.PayloadBytes} " +
                         $"map={_timings.Elapsed(TransferPhase.Map, now)}ms " +
                         $"simulation={_timings.Elapsed(TransferPhase.Simulation, now)}ms.");
            }
            _transferDetails.TriggerUpdate();
        }

        private sealed class TransferDetails : IJsonWritable
        {
            private readonly TransferTimings _data;
            public long Now;
            public long EditsDone;
            public long EditsTotal;
            public TransferPhase Phase;
            public TransferDetails(TransferTimings data) => _data = data;

            public void Write(IJsonWriter writer)
            {
                writer.TypeBegin(typeof(TransferDetails).FullName);
                writer.PropertyName("phase"); writer.Write(Phase.ToString());
                writer.PropertyName("host"); writer.Write(_data.Elapsed(TransferPhase.Host, Now));
                writer.PropertyName("cache"); writer.Write(_data.Elapsed(TransferPhase.Cache, Now));
                writer.PropertyName("network"); writer.Write(_data.Elapsed(TransferPhase.Network, Now));
                writer.PropertyName("map"); writer.Write(_data.Elapsed(TransferPhase.Map, Now));
                writer.PropertyName("simulation"); writer.Write(_data.Elapsed(TransferPhase.Simulation, Now));
                writer.PropertyName("cachedBytes"); writer.Write(_data.CachedBytes);
                writer.PropertyName("payloadBytes"); writer.Write(_data.PayloadBytes);
                writer.PropertyName("verifiedRate"); writer.Write(_data.VerifiedRate);
                writer.PropertyName("editsDone"); writer.Write(EditsDone);
                writer.PropertyName("editsTotal"); writer.Write(EditsTotal);
                writer.TypeEnd();
            }
        }
    }
}
