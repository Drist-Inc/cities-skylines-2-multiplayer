using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Systems;

namespace CS2M.Commands.Data.City
{
    public enum TaxChangeKind : byte
    {
        Area = 0,
        ResidentialJobLevel = 1,
        CommercialResource = 2,
        IndustrialResource = 3,
        OfficeResource = 4,
        Total = 5,
    }

    public class TaxRateCommand : CommandBase
    {
        public TaxChangeKind Kind { get; set; }
        public int Key { get; set; }
        public long ResourceKey { get; set; }
        public int Rate { get; set; }
    }

    public class ServiceBudgetCommand : CommandBase
    {
        public NetPrefabKey ServicePrefab { get; set; }
        public int Percentage { get; set; }
    }

    public class ServiceFeeCommand : CommandBase
    {
        public int Resource { get; set; }
        public float Amount { get; set; }
    }

    public class LoanChangeCommand : CommandBase
    {
        public int Amount { get; set; }
    }

    public class DevTreePurchaseCommand : CommandBase
    {
        public NetPrefabKey NodePrefab { get; set; }
    }

    public class MapTileUnlockCommand : CommandBase
    {
        public ulong TileNetId { get; set; }
    }

    public class MapTilePurchaseCommand : CommandBase
    {
        public List<ulong> TileNetIds { get; set; }
        public int QuotedCost { get; set; }
    }

    public class BuildingHistoricalCommand : CommandBase
    {
        public ulong BuildingNetId { get; set; }
        public bool Historical { get; set; }
    }

    public class PolicyModifyCommand : CommandBase
    {
        public bool IsCityTarget { get; set; }
        public ulong TargetNetId { get; set; }
        public NetPrefabKey PolicyPrefab { get; set; }
        public bool Active { get; set; }
        public float Adjustment { get; set; }
    }

    public class CustomNameCommand : CommandBase
    {
        public bool IsCityTarget { get; set; }
        public ulong TargetNetId { get; set; }
        public ulong[] StreetEdges { get; set; }
        public string Name { get; set; }
    }

    public class RouteColorCommand : CommandBase
    {
        public ulong RouteNetId { get; set; }
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }
        public byte A { get; set; }
    }

    public class ServiceDistrictSyncCommand : CommandBase
    {
        public ulong TargetNetId { get; set; }
        public List<ulong> DistrictNetIds { get; set; }
        public List<ulong> OverlayDistrictNetIds { get; set; }
    }

    public class VehicleModelEntry
    {
        public NetPrefabKey Primary { get; set; }
        public NetPrefabKey Secondary { get; set; }
    }

    public class VehicleModelSyncCommand : CommandBase
    {
        public ulong TargetNetId { get; set; }
        public List<VehicleModelEntry> Models { get; set; }
    }
}
