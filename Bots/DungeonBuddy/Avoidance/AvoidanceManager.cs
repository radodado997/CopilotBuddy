using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Logic.Pathing;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace Bots.DungeonBuddy.Avoidance
{
    public static class AvoidanceManager
    {
        public static readonly List<AvoidInfo> AvoidInfos = new();
        public static readonly List<Avoid> Avoids = new();
        public static readonly List<AvoidCluster> AvoidClusters = new();

        public static void Add(AvoidInfo avoid)
        {
            AvoidInfos.Add(avoid);
        }

        public static void AddRange(IEnumerable<AvoidInfo> avoids)
        {
            AvoidInfos.AddRange(avoids);
        }

        public static void Remove(AvoidInfo avoid)
        {
            AvoidInfos.Remove(avoid);
        }

        public static void RemoveAll(Predicate<AvoidInfo> match)
        {
            AvoidInfos.RemoveAll(match);
        }

        // HB: ClearAvoidPath lives in Helpers.cs, not here.
        // HB AvoidanceManager.Clear() only clears AvoidInfos.
        public static void Clear()
        {
            AvoidInfos.Clear();
        }

        public static void ClearAvoidPath()
        {
            Helpers.ClearAvoidPath();
        }

        // HB smethod_0
        internal static void Update()
        {
            bool changed = Avoids.RemoveAll(a => !a.IsValid) > 0;

            foreach (var obj in ObjectManager.ObjectList)
            {
                foreach (var ai in AvoidInfos.Where(ai => ai.ObjectSelector != null))
                {
                    // HB 6.2.3 Pulse(): uniqueness is (AvoidInfo, WoWObject) pair — allows N AvoidObjects
                    // per AvoidInfo, one per distinct world object (e.g. every forge in range = one entry).
                    if (ai.ObjectSelector(obj) && ai.CanRun(obj) && !Avoids.Any(a => a is AvoidObject ao && ao.AvoidInfo == ai && ao.Object == obj))
                    {
                        changed = true;
                        Avoids.Add(new AvoidObject(ai, obj));
                    }
                }
            }

            foreach (var ai in AvoidInfos.Where(ai => ai.LocationSelector != null))
            {
                if (ai.CanRun(null) && !Avoids.Any(a => a is AvoidLocation al && al.AvoidInfo == ai))
                {
                    changed = true;
                    Avoids.Add(new AvoidLocation(ai));
                }
            }

            foreach (var avoid in Avoids)
            {
                var oldLoc = avoid.Location;
                avoid.vmethod_0();
                if (oldLoc != avoid.Location && !changed)
                    changed = true;
            }

            if (changed)
                Helpers.BuildClusters(Avoids, AvoidClusters);
        }

        // Compatibility wrappers used by current DungeonBuddy/ScriptHelpers call sites.
        public static bool IsInAvoidance(WoWPoint location)
        {
            return Avoids.Any(a => a.IsPointInAvoid(location));
        }

        internal readonly record struct AvoidZone(WoWPoint Location, float Radius);

        public static WoWPoint GetSafePoint(WoWPoint from, float minDistance = 10f) =>
            GetSafePoint(from, minDistance, null, null);

        public static WoWPoint GetSafePoint(WoWPoint from, float minDistance, Func<WoWPoint, bool>? additionalValidator) =>
            GetSafePoint(from, minDistance, additionalValidator, null);

        public static WoWPoint GetSafePoint(
            WoWPoint from,
            float minDistance,
            Func<WoWPoint, bool>? additionalValidator,
            Func<WoWPoint, bool>? preferredValidator)
        {
            var snapshot = Avoids
                .Where(a => a != null && a.IsValid && a.Radius > 0f && a.Location != WoWPoint.Zero)
                .Select(a => new AvoidZone(a.Location, a.Radius))
                .ToArray();

            bool CheckNav(WoWPoint origin, WoWPoint candidate)
            {
                return Navigator.NavigationProvider == null || Navigator.CanNavigateFully(origin, candidate);
            }

            bool StrictValidator(WoWPoint candidate)
            {
                if (Navigator.NavigationProvider != null && Navigator.IsNavigatorLoaded &&
                    !Navigator.CanNavigateWithinDistance(from, candidate, from.Distance(candidate) * 1.8f + 4f))
                    return false;
                return true;
            }

            return SelectSafeEscapePoint(
                from,
                minDistance,
                snapshot,
                IsInAvoidance,
                CheckNav,
                StrictValidator,
                Helpers.SnapToNavHeight,
                preferredValidator,
                additionalValidator);
        }

        internal static WoWPoint SelectSafeEscapePoint(
            WoWPoint from,
            float minDistance,
            IReadOnlyList<AvoidZone> avoids,
            Func<WoWPoint, bool>? isPointInAvoidance = null,
            Func<WoWPoint, WoWPoint, bool>? canNavigate = null,
            Func<WoWPoint, bool>? isPointSafeExtra = null,
            Func<WoWPoint, WoWPoint>? adjustHeight = null,
            Func<WoWPoint, bool>? isPointPreferred = null,
            Func<WoWPoint, bool>? isPointMandatorySafe = null)
        {
            if (avoids == null || avoids.Count == 0)
                return from;

            var nearby = avoids
                .Where(a => a.Location != WoWPoint.Zero && a.Radius > 0f &&
                            a.Location.DistanceSqr(from) < (a.Radius + 20f) * (a.Radius + 20f))
                .OrderBy(a => a.Location.DistanceSqr(from))
                .ToArray();

            if (nearby.Length == 0)
                return from;

            Func<WoWPoint, bool> insideAvoid = isPointInAvoidance ??
                (pt => nearby.Any(a => pt.Distance2D(a.Location) <= a.Radius));

            WoWPoint? TryFindCandidate(bool enforceExtra)
            {
                WoWPoint? unpreferredFallback = null;
                foreach (AvoidZone zone in nearby)
                {
                    float dx = from.X - zone.Location.X;
                    float dy = from.Y - zone.Location.Y;
                    float dist2D = MathF.Sqrt(dx * dx + dy * dy);
                    float baseAngle = dist2D >= 0.05f ? MathF.Atan2(dy, dx) : 0f;

                    var clearances = new List<float>();
                    void AddClearance(float value)
                    {
                        if (value > 0f && !clearances.Any(c => MathF.Abs(c - value) < 0.5f))
                            clearances.Add(value);
                    }

                    if (minDistance > 0f && minDistance < 4f)
                        AddClearance(minDistance);
                    AddClearance(4f);
                    AddClearance(7f);
                    AddClearance(MathF.Max(10f, minDistance));
                    AddClearance(15f);
                    if (dist2D > 0.05f && minDistance > 0f)
                        AddClearance(dist2D + minDistance);

                    float[] angleOffsetsDeg = { 0f, 30f, -30f, 60f, -60f, 90f, -90f, 120f, -120f, 150f, -150f, 180f };
                    foreach (float clearance in clearances)
                    {
                        float radialDist = MathF.Max(zone.Radius + clearance, dist2D + 2.5f);
                        foreach (float deg in angleOffsetsDeg)
                        {
                            float angle = baseAngle + deg * (MathF.PI / 180f);
                            var raw = new WoWPoint(
                                zone.Location.X + MathF.Cos(angle) * radialDist,
                                zone.Location.Y + MathF.Sin(angle) * radialDist,
                                from.Z);
                            WoWPoint candidate = adjustHeight != null ? adjustHeight(raw) : raw;
                            if (candidate.Distance2D(from) < 1.5f)
                                continue;
                            if (insideAvoid(candidate))
                                continue;
                            if (canNavigate != null && !canNavigate(from, candidate))
                                continue;
                            if (isPointMandatorySafe != null && !isPointMandatorySafe(candidate))
                                continue;
                            if (enforceExtra && isPointSafeExtra != null && !isPointSafeExtra(candidate))
                                continue;
                            if (enforceExtra && isPointPreferred != null && !isPointPreferred(candidate))
                            {
                                unpreferredFallback ??= candidate;
                                continue;
                            }
                            return candidate;
                        }
                    }
                }
                return unpreferredFallback;
            }

            WoWPoint? strictMatch = TryFindCandidate(enforceExtra: true);
            if (strictMatch.HasValue)
                return strictMatch.Value;

            if (isPointSafeExtra != null)
            {
                WoWPoint? relaxedMatch = TryFindCandidate(enforceExtra: false);
                if (relaxedMatch.HasValue)
                    return relaxedMatch.Value;
            }

            return from;
        }
    }
}
