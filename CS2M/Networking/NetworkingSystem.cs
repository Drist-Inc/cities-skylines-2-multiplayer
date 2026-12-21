using CS2M.Helpers;
using Unity.Entities;

namespace CS2M.Networking
{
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
