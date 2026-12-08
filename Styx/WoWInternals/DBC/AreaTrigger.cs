using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Styx.Logic.Pathing;
using Styx.Patchables;

namespace Styx.WoWInternals.DBC
{
    public static class AreaTrigger
    {
        private const int MaxIndexSpan = 50000;
        private static readonly object CacheSync = new();
        private static Dictionary<uint, List<AreaTriggerDbcRecord>>? _byMap;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct AreaTriggerDbcRecord
        {
            public uint Id;
            public uint MapId;
            public float X;
            public float Y;
            public float Z;
            public float Radius;
            public float BoxLength;
            public float BoxWidth;
            public float BoxHeight;
            public float BoxYaw;
        }

        internal static void ClearCache()
        {
            lock (CacheSync)
                _byMap = null;
        }

        public static IReadOnlyList<WoWPoint> FindTriggerPointsNear(
            uint mapId,
            WoWPoint origin,
            float maxHorizontalDistance = 45f,
            float maxVerticalDistance = 20f)
        {
            if (origin == WoWPoint.Zero || !origin.IsValid)
                return Array.Empty<WoWPoint>();

            Dictionary<uint, List<AreaTriggerDbcRecord>>? mapIndex = EnsureLoaded();
            if (mapIndex == null || !mapIndex.TryGetValue(mapId, out var records) || records.Count == 0)
                return Array.Empty<WoWPoint>();

            float maxHorizSqr = maxHorizontalDistance * maxHorizontalDistance;
            var matches = new List<(float DistSqr, WoWPoint Point)>();
            foreach (var rec in records)
            {
                if (!float.IsFinite(rec.X) || !float.IsFinite(rec.Y) || !float.IsFinite(rec.Z))
                    continue;
                if (MathF.Abs(rec.Z - origin.Z) > maxVerticalDistance)
                    continue;

                float dx = rec.X - origin.X;
                float dy = rec.Y - origin.Y;
                float horizSqr = dx * dx + dy * dy;
                if (horizSqr > maxHorizSqr)
                    continue;

                float dz = rec.Z - origin.Z;
                matches.Add((horizSqr + dz * dz, new WoWPoint(rec.X, rec.Y, rec.Z)));
            }

            if (matches.Count == 0)
                return Array.Empty<WoWPoint>();

            return matches
                .OrderBy(m => m.DistSqr)
                .Select(m => m.Point)
                .ToArray();
        }

        private static Dictionary<uint, List<AreaTriggerDbcRecord>>? EnsureLoaded()
        {
            lock (CacheSync)
            {
                if (_byMap != null)
                    return _byMap;

                var table = StyxWoW.Db?[ClientDb.AreaTrigger];
                if (table == null || !table.IsValid || !table.IsLoaded)
                    return null;

                int minIndex = table.MinIndex;
                int maxIndex = table.MaxIndex;
                int expectedSize = Marshal.SizeOf<AreaTriggerDbcRecord>();
                if (table.RecordSize < expectedSize || minIndex < 0 || maxIndex < minIndex || (maxIndex - minIndex) > MaxIndexSpan)
                    return null;

                var loaded = new Dictionary<uint, List<AreaTriggerDbcRecord>>();
                for (uint id = (uint)minIndex; id <= (uint)maxIndex; id++)
                {
                    var row = table.GetRow(id);
                    if (row == null || !row.IsValid)
                        continue;

                    var rec = row.GetStruct<AreaTriggerDbcRecord>();
                    if (rec.Id == 0)
                        continue;

                    if (!loaded.TryGetValue(rec.MapId, out var list))
                    {
                        list = new List<AreaTriggerDbcRecord>();
                        loaded[rec.MapId] = list;
                    }
                    list.Add(rec);
                }

                if (loaded.Count == 0)
                    return null;

                _byMap = loaded;
                return _byMap;
            }
        }
    }
}
