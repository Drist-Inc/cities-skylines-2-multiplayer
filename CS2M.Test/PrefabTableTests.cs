using CS2M.Systems;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    public class PrefabTableTests
    {
        private static Entity Prefab(int index) => new Entity { Index = index, Version = 1 };

        [Test]
        public void FallbackRequiresExactTypeAndName()
        {
            var index = new PrefabFallbackIndex();
            index.Add("BuildingPrefab", "TransformerStation01", Prefab(1));
            index.Add("RoadPrefab", "TransformerStation01", Prefab(2));

            var building = new NetPrefabKey("BuildingPrefab", "TransformerStation01");
            Assert.That(index.TryResolve(building, out Entity match), Is.True);
            Assert.That(match, Is.EqualTo(Prefab(1)));
            Assert.That(index.TryResolve(new NetPrefabKey("ObjectPrefab", building.Name), out _), Is.False);
            Assert.That(index.TryResolve(new NetPrefabKey("buildingprefab", building.Name), out _), Is.False);
            Assert.That(index.TryResolve(new NetPrefabKey(building.TypeName, "transformerstation01"), out _), Is.False);
        }

        [Test]
        public void DistinctCandidatesRemainAmbiguousEvenAfterAThirdMatch()
        {
            var index = new PrefabFallbackIndex();
            var road = new NetPrefabKey("RoadPrefab", "Alley");
            index.Add(road.TypeName, road.Name, Prefab(1));
            index.Add(road.TypeName, road.Name, Prefab(2));
            Assert.That(index.TryResolve(road, out Entity match), Is.False);
            Assert.That(match, Is.EqualTo(Entity.Null));

            index.Add(road.TypeName, road.Name, Prefab(3));
            Assert.That(index.TryResolve(road, out _), Is.False);
        }

        [Test]
        public void NullOrRepeatedEntityDoesNotCreateAnotherCandidate()
        {
            var index = new PrefabFallbackIndex();
            var key = new NetPrefabKey("RoadPrefab", "Alley");
            index.Add(key.TypeName, key.Name, Entity.Null);
            Assert.That(index.TryResolve(key, out _), Is.False);

            index.Add(key.TypeName, key.Name, Prefab(1));
            index.Add(key.TypeName, key.Name, Prefab(1));
            index.Add(key.TypeName, key.Name, Entity.Null);
            Assert.That(index.TryResolve(key, out Entity match), Is.True);
            Assert.That(match, Is.EqualTo(Prefab(1)));
        }
    }
}
