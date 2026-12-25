using CS2M.Helpers;
using Unity.Entities;

namespace CS2M.Networking
{
    // Poll once more before the tool phase reserves this frame for a remote action.
    public partial class PreToolNetworkSystem : SystemBase
    {
        protected override void OnUpdate() => NetworkInterface.Instance.LocalPlayer.PollGameplay();
    }

    public partial class NetworkingSystem : SystemBase
    {
        protected override void OnCreate()
        {
            base.OnCreate();
        }

        protected override void OnUpdate()
        {
            TestPipeServer.Instance?.Poll();
            NetworkInterface.Instance.OnUpdate();
        }
    }
}
