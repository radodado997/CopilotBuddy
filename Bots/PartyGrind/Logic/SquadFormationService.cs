using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    /// <summary>
    /// Handles deterministic non-overlapping combat positioning (melee flank arcs,
    /// ranged/healer standoff slots), breadcrumb travel following, and mount policy gating.
    /// </summary>
    public sealed class SquadTravelProgress
    {
        public long LastReachedSequence { get; set; }
        public int RouteGeneration { get; set; }
        public uint MapId { get; set; }
        public ulong LeaderGuid { get; set; }
    }

    public static class SquadFormationService
    {
        private const float Deg2Rad = MathF.PI / 180f;

        /// <summary>
        /// Computes a non-overlapping flank position behind <paramref name="targetPos"/> for melee DPS.
        /// Guarantees >= 2.0 yd separation across all slots for 1–5 melee attackers.
        /// </summary>
        public static WoWPoint ComputeMeleeFlankPosition(
            WoWPoint targetPos,
            float targetFacingRadians,
            float meleeFlankRadius,
            int meleeSlotIndex,
            int totalMeleeCount,
            float targetCombatReach = 1.5f)
        {
            float minReachRadius = MathF.Max(2.2f, targetCombatReach + 1.2f);
            float radius = MathF.Max(MathF.Max(totalMeleeCount >= 4 ? 3.4f : totalMeleeCount == 3 ? 3.0f : 2.2f, meleeFlankRadius), minReachRadius);
            float behindAngle = targetFacingRadians + MathF.PI;

            float[] offsetsDeg = totalMeleeCount switch
            {
                <= 1 => new[] { 0f },
                2 => new[] { -35f, 35f },
                _ => new[] { -40f, 40f, 0f, -75f, 75f }
            };

            float angleOffset = offsetsDeg[Math.Abs(meleeSlotIndex) % offsetsDeg.Length] * Deg2Rad;
            float angle = behindAngle + angleOffset;

            return new WoWPoint(
                targetPos.X + MathF.Cos(angle) * radius,
                targetPos.Y + MathF.Sin(angle) * radius,
                targetPos.Z);
        }

        public static WoWPoint ComputeDungeonMeleePosition(
            WoWPoint targetPos,
            WoWPoint tankPos,
            float targetFacingRadians,
            float meleeFlankRadius,
            int meleeSlotIndex,
            int totalMeleeCount,
            float targetCombatReach = 1.5f)
        {
            float dx = tankPos.X - targetPos.X;
            float dy = tankPos.Y - targetPos.Y;
            float tankDist = MathF.Sqrt(dx * dx + dy * dy);

            float ux;
            float uy;
            if (tankDist > 0.25f)
            {
                ux = dx / tankDist;
                uy = dy / tankDist;
            }
            else
            {
                ux = MathF.Cos(targetFacingRadians);
                uy = MathF.Sin(targetFacingRadians);
            }

            float px = -uy;
            float py = ux;

            float minReachRadius = MathF.Max(2.2f, targetCombatReach + 1.2f);
            float safeMeleeReach = MathF.Max(minReachRadius, targetCombatReach + 2.2f);
            float requestedRadius = MathF.Max(MathF.Max(totalMeleeCount >= 4 ? 3.4f : totalMeleeCount == 3 ? 3.0f : 2.2f, meleeFlankRadius), minReachRadius);
            float radius = MathF.Min(requestedRadius, safeMeleeReach);

            float[] offsetsDeg = totalMeleeCount switch
            {
                <= 1 => new[] { 0f },
                2 => new[] { -30f, 30f },
                _ => new[] { -35f, 35f, 0f, -55f, 55f }
            };

            float angleOffset = offsetsDeg[Math.Abs(meleeSlotIndex) % offsetsDeg.Length] * Deg2Rad;
            float axial = MathF.Cos(angleOffset) * radius;
            float lateral = MathF.Sin(angleOffset) * radius;

            if (tankDist > 0.25f && axial < tankDist)
                axial = tankDist;

            float swingReach = MathF.Max(radius, targetCombatReach + 2.83f);
            float meleeGateReach = MathF.Max(5.0f, targetCombatReach + 2.8333334f);
            bool tankInsideMeleeGate = tankDist <= meleeGateReach;
            float maxMeleeReach = totalMeleeCount > 1 && tankDist > swingReach && tankInsideMeleeGate
                ? MathF.Max(swingReach, meleeGateReach - 0.16f)
                : swingReach;

            if (tankInsideMeleeGate)
            {
                if (totalMeleeCount <= 1 && axial > meleeGateReach - 0.25f)
                {
                    float minNonAheadAxial = MathF.Max(0f, tankDist - 0.6f);
                    axial = MathF.Max(minNonAheadAxial, meleeGateReach - 0.25f);
                }
                else if (totalMeleeCount > 1)
                {
                    float currentLateralLimit = axial < maxMeleeReach
                        ? MathF.Sqrt(MathF.Max(0f, maxMeleeReach * maxMeleeReach - axial * axial))
                        : 0f;
                    if (currentLateralLimit < 0.8f)
                    {
                        float minNonAheadAxial = MathF.Max(0f, tankDist - 0.6f);
                        float desiredAxial = MathF.Max(minNonAheadAxial, MathF.Min(axial, maxMeleeReach - 0.5f));
                        axial = MathF.Min(axial, desiredAxial);
                    }
                }
            }

            if (totalMeleeCount <= 1 && axial >= maxMeleeReach)
            {
                lateral = 0f;
            }
            else
            {
                float lateralLimit = axial < maxMeleeReach
                    ? MathF.Sqrt(MathF.Max(0f, maxMeleeReach * maxMeleeReach - axial * axial))
                    : 2.0f;
                int activeSlotCount = Math.Min(Math.Max(1, totalMeleeCount), offsetsDeg.Length);
                float maxPatternLateral = 0f;
                for (int i = 0; i < activeSlotCount; i++)
                {
                    float candidateLateral = MathF.Abs(MathF.Sin(offsetsDeg[i] * Deg2Rad) * radius);
                    if (candidateLateral > maxPatternLateral)
                        maxPatternLateral = candidateLateral;
                }
                if (maxPatternLateral > lateralLimit && maxPatternLateral > 0.001f)
                    lateral *= lateralLimit / maxPatternLateral;
            }

            float z = tankPos.Distance(targetPos) > meleeGateReach ? tankPos.Z : targetPos.Z;
            return new WoWPoint(
                targetPos.X + ux * axial + px * lateral,
                targetPos.Y + uy * axial + py * lateral,
                z);
        }

        public static bool IsPositionAheadOfTank(
            WoWPoint position,
            WoWPoint targetPos,
            WoWPoint tankPos,
            float tolerance = 0.75f)
        {
            float dx = tankPos.X - targetPos.X;
            float dy = tankPos.Y - targetPos.Y;
            float tankDist = MathF.Sqrt(dx * dx + dy * dy);
            if (tankDist <= 0.25f)
                return false;

            float ux = dx / tankDist;
            float uy = dy / tankDist;
            float proj = (position.X - targetPos.X) * ux + (position.Y - targetPos.Y) * uy;
            return proj < tankDist - tolerance;
        }

        /// <summary>
        /// Computes a non-overlapping standoff position behind <paramref name="tankPos"/>
        /// for ranged DPS or Healers (typically 18–24 yd behind the tank, away from the active mob).
        /// </summary>
        public static WoWPoint ComputeStandoffPosition(
            WoWPoint tankPos,
            float tankFacingRadians,
            WoWPoint? focusTargetPos,
            float standoffDistance,
            int backlineSlotIndex,
            int totalBacklineCount)
        {
            float dist = Math.Clamp(standoffDistance, 18f, 24f);

            // Backward direction points away from the focus target behind the tank,
            // falling back to opposite the tank's facing direction when no target exists.
            float backAngle;
            if (focusTargetPos.HasValue)
            {
                float dx = tankPos.X - focusTargetPos.Value.X;
                float dy = tankPos.Y - focusTargetPos.Value.Y;
                if ((dx * dx + dy * dy) > 0.25f)
                    backAngle = MathF.Atan2(dy, dx);
                else
                    backAngle = tankFacingRadians + MathF.PI;
            }
            else
            {
                backAngle = tankFacingRadians + MathF.PI;
            }

            float dirX = MathF.Cos(backAngle);
            float dirY = MathF.Sin(backAngle);
            // Perpendicular unit vector for lateral spread (+/- 4.5 yd)
            float perpX = -dirY;
            float perpY = dirX;

            float[] lateralOffsets = totalBacklineCount switch
            {
                <= 1 => new[] { 0f },
                2 => new[] { -4.0f, 4.0f },
                _ => new[] { -4.5f, 4.5f, 0f, -9.0f, 9.0f }
            };

            float lateral = lateralOffsets[Math.Abs(backlineSlotIndex) % lateralOffsets.Length];
            // Keep overall radial standoff within 18-24 yd by projecting longitudinal distance inside the triangle
            float maxAxial = MathF.Sqrt(MathF.Max(1.0f, dist * dist - lateral * lateral));
            float axial = Math.Clamp(maxAxial, 18f, dist);

            return new WoWPoint(
                tankPos.X + dirX * axial + perpX * lateral,
                tankPos.Y + dirY * axial + perpY * lateral,
                tankPos.Z);
        }

        private static bool TryResolveNextBreadcrumbTarget(
            WoWPoint memberPos,
            SquadLeaderState leader,
            SquadTravelProgress? progress,
            float arrivalRadius,
            float triggerLeaderDistance,
            out List<SquadBreadcrumb> route,
            out WoWPoint nextTarget)
        {
            nextTarget = WoWPoint.Zero;
            if (leader.Breadcrumbs == null || leader.Breadcrumbs.Count == 0)
            {
                route = new List<SquadBreadcrumb>();
                return false;
            }

            route = leader.Breadcrumbs.Where(b => b.MapId == leader.MapId).ToList();
            int routeGeneration = route.Count > 0 ? route[^1].RouteGeneration : 0;
            bool routeTrimmedPastProgress = progress != null && route.Count > 0 &&
                progress.LastReachedSequence > route[^1].Sequence;
            if (progress != null && (progress.MapId != leader.MapId || progress.LeaderGuid != leader.LeaderGuid ||
                                     progress.RouteGeneration != routeGeneration || routeTrimmedPastProgress))
            {
                progress.LastReachedSequence = 0;
                progress.MapId = leader.MapId;
                progress.LeaderGuid = leader.LeaderGuid;
                progress.RouteGeneration = routeGeneration;
            }

            int nearest = -1;
            float bestDist = float.MaxValue;
            for (int i = 0; i < route.Count; i++)
            {
                var bc = route[i];
                if (bc.RouteGeneration != routeGeneration)
                    continue;
                if (progress != null && bc.Sequence <= progress.LastReachedSequence)
                    continue;
                float d = memberPos.Distance(new WoWPoint(bc.X, bc.Y, bc.Z));
                if (d <= bestDist)
                {
                    nearest = i;
                    bestDist = d;
                }
            }

            bool hasFarUnreachedSegment = nearest >= 0 && bestDist > 60f;
            bool teleportedBackFromTail = nearest < 0 && route.Count > 0 &&
                memberPos.Distance(new WoWPoint(route[^1].X, route[^1].Y, route[^1].Z)) > 60f;
            if (progress != null && progress.LastReachedSequence > 0 && (hasFarUnreachedSegment || teleportedBackFromTail))
            {
                int rewindNearest = -1;
                float rewindBestDist = float.MaxValue;
                for (int i = 0; i < route.Count; i++)
                {
                    var bc = route[i];
                    if (bc.RouteGeneration != routeGeneration || bc.Sequence > progress.LastReachedSequence)
                        continue;
                    float d = memberPos.Distance(new WoWPoint(bc.X, bc.Y, bc.Z));
                    if (d <= 25f && d < rewindBestDist)
                    {
                        rewindBestDist = d;
                        rewindNearest = i;
                    }
                }
                if (rewindNearest >= 0)
                {
                    if (rewindNearest + 1 < route.Count &&
                        route[rewindNearest + 1].RouteGeneration == routeGeneration)
                    {
                        var curPt = new WoWPoint(route[rewindNearest].X, route[rewindNearest].Y, route[rewindNearest].Z);
                        var nextPt = new WoWPoint(route[rewindNearest + 1].X, route[rewindNearest + 1].Y, route[rewindNearest + 1].Z);
                        float segX = nextPt.X - curPt.X;
                        float segY = nextPt.Y - curPt.Y;
                        float segZ = nextPt.Z - curPt.Z;
                        float segLenSq = segX * segX + segY * segY + segZ * segZ;
                        if (segLenSq > 0.01f)
                        {
                            float dot = (memberPos.X - curPt.X) * segX +
                                        (memberPos.Y - curPt.Y) * segY +
                                        (memberPos.Z - curPt.Z) * segZ;
                            float nextDist = memberPos.Distance(nextPt);
                            if (dot > 0f && dot <= segLenSq && nextDist <= 25f)
                            {
                                rewindNearest++;
                                rewindBestDist = nextDist;
                            }
                        }
                    }

                    progress.LastReachedSequence = rewindNearest > 0 ? route[rewindNearest - 1].Sequence : 0;
                    nearest = rewindNearest;
                    bestDist = rewindBestDist;
                }
            }

            if (progress != null && nearest >= 0 && bestDist < arrivalRadius)
                progress.LastReachedSequence = route[nearest].Sequence;

            float distToLeader = memberPos.Distance(new WoWPoint(leader.X, leader.Y, leader.Z));
            if (distToLeader > triggerLeaderDistance && route.Count > 0)
            {
                int next = bestDist < arrivalRadius ? nearest + 1 : nearest;
                if (next >= 0 && next < route.Count)
                {
                    var chosen = route[next];
                    nextTarget = new WoWPoint(chosen.X, chosen.Y, chosen.Z);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Computes travel formation follow point using leader breadcrumbs and a small slot offset
        /// so 3–5 clients travel naturally in column/stagger without stacking on one coordinate.
        /// </summary>
        public static WoWPoint ComputeTravelFollowPosition(
            WoWPoint memberPos,
            SquadLeaderState leader,
            int memberSlotIndex,
            SquadTravelProgress? progress = null)
        {
            var leaderPos = new WoWPoint(leader.X, leader.Y, leader.Z);
            WoWPoint baseAnchor = leaderPos;

            if (TryResolveNextBreadcrumbTarget(memberPos, leader, progress, 5f, 22f, out _, out WoWPoint crumbTarget))
                return crumbTarget;

            float backAngle = leader.Facing + MathF.PI;
            float dirX = MathF.Cos(backAngle);
            float dirY = MathF.Sin(backAngle);
            float perpX = -dirY;
            float perpY = dirX;

            float trailDist = 3.0f + (Math.Max(0, memberSlotIndex) * 2.5f);
            float lateral = (memberSlotIndex % 2 == 0 ? 1f : -1f) * (1.5f + (memberSlotIndex / 2) * 1.2f);
            float resumeDistance = leader.ResumeDistance > 0f
                ? leader.ResumeDistance
                : (SquadContext.ActiveSettings?.ResumeDistance ?? 20.0f);
            float maxOffset = Math.Max(0.5f, resumeDistance - 2.6f);
            float offsetMag = MathF.Sqrt(trailDist * trailDist + lateral * lateral);
            if (offsetMag > maxOffset)
            {
                float scale = maxOffset / offsetMag;
                trailDist *= scale;
                lateral *= scale;
            }

            return new WoWPoint(
                baseAnchor.X + dirX * trailDist + perpX * lateral,
                baseAnchor.Y + dirY * trailDist + perpY * lateral,
                baseAnchor.Z);
        }

        public static WoWPoint ComputeDungeonFollowPosition(
            WoWPoint memberPos,
            SquadLeaderState leader,
            int memberSlotIndex,
            SquadTravelProgress? progress = null)
        {
            var leaderPos = new WoWPoint(leader.X, leader.Y, leader.Z);
            int clampedSlot = Math.Max(0, memberSlotIndex);
            float desiredTrail = 2.8f + clampedSlot * 1.9f;
            float lateral = (clampedSlot % 2 == 0 ? 1f : -1f) * Math.Min(1.1f, 0.55f + (clampedSlot / 2) * 0.45f);

            if (TryResolveNextBreadcrumbTarget(memberPos, leader, progress, 4.5f, 16f, out var route, out WoWPoint crumbTarget))
                return crumbTarget;

            if (route.Count >= 1)
            {
                for (int i = route.Count - 1; i >= 0; i--)
                {
                    var bcPt = new WoWPoint(route[i].X, route[i].Y, route[i].Z);
                    float dLeader = leaderPos.Distance(bcPt);
                    if (dLeader >= desiredTrail * 0.7f && dLeader <= desiredTrail + 6.0f)
                    {
                        float dx = bcPt.X - leaderPos.X;
                        float dy = bcPt.Y - leaderPos.Y;
                        float len = MathF.Sqrt(dx * dx + dy * dy);
                        if (len > 0.1f)
                        {
                            float ux = dx / len;
                            float uy = dy / len;
                            float px = -uy;
                            float py = ux;
                            return new WoWPoint(
                                leaderPos.X + ux * desiredTrail + px * lateral,
                                leaderPos.Y + uy * desiredTrail + py * lateral,
                                bcPt.Z);
                        }
                    }
                }
            }

            float backAngle = leader.Facing + MathF.PI;
            float dirX = MathF.Cos(backAngle);
            float dirY = MathF.Sin(backAngle);
            float perpX = -dirY;
            float perpY = dirX;

            return new WoWPoint(
                leaderPos.X + dirX * desiredTrail + perpX * lateral,
                leaderPos.Y + dirY * desiredTrail + perpY * lateral,
                leaderPos.Z);
        }

        public static WoWPoint ComputeDungeonStandoffPosition(
            WoWPoint tankPos,
            float tankFacingRadians,
            WoWPoint? focusTargetPos,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            float standoffDistance,
            int backlineSlotIndex,
            int totalBacklineCount,
            Func<WoWPoint, WoWPoint, bool>? lineOfSightCheck,
            Func<WoWPoint, bool>? isReachableCheck) =>
            ComputeDungeonStandoffPosition(
                tankPos,
                tankFacingRadians,
                focusTargetPos,
                breadcrumbs,
                mapId,
                standoffDistance,
                backlineSlotIndex,
                totalBacklineCount,
                lineOfSightCheck,
                isReachableCheck,
                null);

        public static WoWPoint ComputeDungeonStandoffPosition(
            WoWPoint tankPos,
            float tankFacingRadians,
            WoWPoint? focusTargetPos,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            float standoffDistance,
            int backlineSlotIndex,
            int totalBacklineCount,
            Func<WoWPoint, WoWPoint, bool>? lineOfSightCheck = null,
            Func<WoWPoint, bool>? isReachableCheck = null,
            Func<WoWPoint, bool>? isPointSafe = null) =>
            ComputeDungeonStandoffPositionResolved(
                tankPos,
                tankFacingRadians,
                focusTargetPos,
                breadcrumbs,
                mapId,
                standoffDistance,
                backlineSlotIndex,
                totalBacklineCount,
                lineOfSightCheck,
                isReachableCheck,
                isPointSafe,
                resolveReachablePoint: null);

        internal static WoWPoint ComputeDungeonStandoffPositionResolved(
            WoWPoint tankPos,
            float tankFacingRadians,
            WoWPoint? focusTargetPos,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            float standoffDistance,
            int backlineSlotIndex,
            int totalBacklineCount,
            Func<WoWPoint, WoWPoint, bool>? lineOfSightCheck = null,
            Func<WoWPoint, bool>? isReachableCheck = null,
            Func<WoWPoint, bool>? isPointSafe = null,
            Func<WoWPoint, WoWPoint?>? resolveReachablePoint = null)
        {
            float dist = Math.Clamp(standoffDistance, 16f, 20f);
            float[] lateralOffsets = totalBacklineCount switch
            {
                <= 1 => new[] { 0f },
                2 => new[] { -1.6f, 1.6f },
                _ => new[] { -1.8f, 1.8f, 0f, -3.2f, 3.2f }
            };
            float lateral = lateralOffsets[Math.Abs(backlineSlotIndex) % lateralOffsets.Length];

            var checkedPoints = new List<WoWPoint>();
            var evaluatedGrounded = new List<WoWPoint>();
            bool hasReachabilityDelegate = resolveReachablePoint != null || isReachableCheck != null;
            Dictionary<(float X, float Y, float Z), WoWPoint?>? reachabilityCache = hasReachabilityDelegate
                ? new Dictionary<(float X, float Y, float Z), WoWPoint?>()
                : null;
            bool MatchesPoint(List<WoWPoint> list, WoWPoint pt) =>
                list.Any(existing => existing.Distance2D(pt) <= 0.01f && MathF.Abs(existing.Z - pt.Z) <= 0.05f);
            bool IsAlreadyChecked(WoWPoint pt) => MatchesPoint(checkedPoints, pt);
            bool IsCandidateSafe(WoWPoint pt) => isPointSafe == null || isPointSafe(pt);

            int breadcrumbProbesRemaining = 4;
            int sweepProbesRemaining = 6;
            WoWPoint? TryResolveReachable(WoWPoint pt, ref int probesRemaining)
            {
                if (!hasReachabilityDelegate)
                    return pt;
                var key = (pt.X, pt.Y, pt.Z);
                if (reachabilityCache!.TryGetValue(key, out WoWPoint? cached))
                    return cached;
                if (probesRemaining <= 0)
                    return null;
                probesRemaining--;
                WoWPoint? resolved = resolveReachablePoint != null
                    ? resolveReachablePoint(pt)
                    : (isReachableCheck!(pt) ? pt : null);
                if (resolved.HasValue && resolved.Value == WoWPoint.Zero)
                    resolved = null;
                checkedPoints.Add(pt);
                if (!resolved.HasValue)
                {
                    reachabilityCache[key] = null;
                    return null;
                }
                WoWPoint grounded = resolved.Value;
                if (resolveReachablePoint != null)
                {
                    bool moved = grounded.Distance(pt) > 0.05f;
                    if (MatchesPoint(evaluatedGrounded, grounded) ||
                        (moved && (!IsCandidateSafe(grounded) || (focusTargetPos.HasValue && grounded.Distance(focusTargetPos.Value) < dist))))
                    {
                        reachabilityCache[key] = null;
                        return null;
                    }
                }
                reachabilityCache[key] = grounded;
                evaluatedGrounded.Add(grounded);
                return grounded;
            }

            WoWPoint? fallbackCandidate = null;
            WoWPoint? safeRearAnchor = null;
            WoWPoint? fallbackSafeBreadcrumb = null;
            if (breadcrumbs != null && breadcrumbs.Count > 0)
            {
                for (int i = breadcrumbs.Count - 1; i >= 0; i--)
                {
                    var bc = breadcrumbs[i];
                    if (bc.MapId != mapId)
                        continue;
                    var bcPt = new WoWPoint(bc.X, bc.Y, bc.Z);
                    float dTank = tankPos.Distance(bcPt);
                    if (dTank >= 6.0f && dTank <= 34.0f && IsCandidateSafe(bcPt))
                    {
                        if (!focusTargetPos.HasValue ||
                            (bcPt.X - tankPos.X) * (tankPos.X - focusTargetPos.Value.X) +
                            (bcPt.Y - tankPos.Y) * (tankPos.Y - focusTargetPos.Value.Y) > 0f)
                        {
                            safeRearAnchor ??= bcPt;
                        }
                        else if (bcPt.Distance2D(focusTargetPos.Value) > tankPos.Distance2D(focusTargetPos.Value))
                        {
                            fallbackSafeBreadcrumb ??= bcPt;
                        }
                    }

                    if (dTank < 4.0f || dTank > 26.0f)
                        continue;
                    if (focusTargetPos.HasValue && bcPt.Distance(focusTargetPos.Value) < focusTargetPos.Value.Distance(tankPos))
                        continue;

                    float dx = bcPt.X - tankPos.X;
                    float dy = bcPt.Y - tankPos.Y;
                    float len = MathF.Sqrt(dx * dx + dy * dy);
                    if (len > 0.25f)
                    {
                        float ux = dx / len;
                        float uy = dy / len;
                        float px = -uy;
                        float py = ux;
                        float clampedDist = Math.Min(dist, dTank + 3.0f);
                        float[] candidateLaterals = lateral != 0f && isPointSafe != null
                            ? new[] { lateral, 0f }
                            : new[] { lateral };
                        foreach (float candLateral in candidateLaterals)
                        {
                            var candidate = new WoWPoint(
                                tankPos.X + ux * clampedDist + px * candLateral,
                                tankPos.Y + uy * clampedDist + py * candLateral,
                                bcPt.Z);
                            if (IsAlreadyChecked(candidate) || !IsCandidateSafe(candidate))
                                continue;
                            if (!focusTargetPos.HasValue || candidate.Distance(focusTargetPos.Value) >= dist)
                            {
                                WoWPoint? resolved = TryResolveReachable(candidate, ref breadcrumbProbesRemaining);
                                if (resolved.HasValue)
                                {
                                    WoWPoint grounded = resolved.Value;
                                    if (lineOfSightCheck == null || !focusTargetPos.HasValue || lineOfSightCheck(grounded, focusTargetPos.Value))
                                        return grounded;
                                    fallbackCandidate ??= grounded;
                                }
                            }
                        }

                        if (isPointSafe != null && !IsAlreadyChecked(bcPt) && IsCandidateSafe(bcPt) &&
                            (!focusTargetPos.HasValue || bcPt.Distance(focusTargetPos.Value) >= dist))
                        {
                            WoWPoint? resolved = TryResolveReachable(bcPt, ref breadcrumbProbesRemaining);
                            if (resolved.HasValue)
                            {
                                WoWPoint grounded = resolved.Value;
                                if (lineOfSightCheck == null || !focusTargetPos.HasValue || lineOfSightCheck(grounded, focusTargetPos.Value))
                                    return grounded;
                                fallbackCandidate ??= grounded;
                            }
                        }
                    }
                }
            }

            WoWPoint? effectiveSafeBreadcrumb = safeRearAnchor ?? fallbackSafeBreadcrumb;
            float backAngle;
            if (focusTargetPos.HasValue)
            {
                float dx = tankPos.X - focusTargetPos.Value.X;
                float dy = tankPos.Y - focusTargetPos.Value.Y;
                bool useRearAnchor = false;
                if (isPointSafe != null && safeRearAnchor.HasValue)
                {
                    float rdx = safeRearAnchor.Value.X - tankPos.X;
                    float rdy = safeRearAnchor.Value.Y - tankPos.Y;
                    if (rdx != 0f || rdy != 0f)
                    {
                        backAngle = MathF.Atan2(rdy, rdx);
                        useRearAnchor = true;
                    }
                    else
                    {
                        backAngle = (dx != 0f || dy != 0f) ? MathF.Atan2(dy, dx) : tankFacingRadians + MathF.PI;
                    }
                }
                else
                {
                    backAngle = (dx != 0f || dy != 0f)
                        ? MathF.Atan2(dy, dx)
                        : tankFacingRadians + MathF.PI;
                }

                if (!useRearAnchor && effectiveSafeBreadcrumb.HasValue && isPointSafe != null)
                {
                    float rdx = effectiveSafeBreadcrumb.Value.X - tankPos.X;
                    float rdy = effectiveSafeBreadcrumb.Value.Y - tankPos.Y;
                    float candX = tankPos.X + MathF.Cos(backAngle) * dist;
                    float candY = tankPos.Y + MathF.Sin(backAngle) * dist;
                    if (!IsCandidateSafe(new WoWPoint(candX, candY, tankPos.Z)) && (rdx != 0f || rdy != 0f))
                        backAngle = MathF.Atan2(rdy, rdx);
                }
            }
            else if (isPointSafe != null && effectiveSafeBreadcrumb.HasValue &&
                     (effectiveSafeBreadcrumb.Value.X != tankPos.X || effectiveSafeBreadcrumb.Value.Y != tankPos.Y))
            {
                backAngle = MathF.Atan2(effectiveSafeBreadcrumb.Value.Y - tankPos.Y, effectiveSafeBreadcrumb.Value.X - tankPos.X);
            }
            else
            {
                backAngle = tankFacingRadians + MathF.PI;
            }

            float axial = MathF.Sqrt(MathF.Max(1.0f, dist * dist - lateral * lateral));
            float[] sweepDegrees = isPointSafe != null
                ? new[] { 0f, 30f, -30f, 60f, -60f, 90f, -90f, 120f, -120f, 150f, -150f, 180f }
                : new[] { 0f };

            WoWPoint? firstReachableCandidate = null;
            foreach (float deg in sweepDegrees)
            {
                float angle = backAngle + deg * (MathF.PI / 180f);
                float dirX = MathF.Cos(angle);
                float dirY = MathF.Sin(angle);
                float perpX = -dirY;
                float perpY = dirX;
                float stepAxial = axial;
                if (isPointSafe != null && focusTargetPos.HasValue)
                {
                    float dotFocus = (focusTargetPos.Value.X - tankPos.X) * dirX +
                                     (focusTargetPos.Value.Y - tankPos.Y) * dirY;
                    if (dotFocus > 0f)
                    {
                        bool hasBreadcrumbInDirection = effectiveSafeBreadcrumb.HasValue &&
                            (effectiveSafeBreadcrumb.Value.X - tankPos.X) * dirX +
                            (effectiveSafeBreadcrumb.Value.Y - tankPos.Y) * dirY > 0f;
                        if (!hasBreadcrumbInDirection)
                            continue;
                        stepAxial = MathF.Min(dist + 10f, MathF.Max(axial, dotFocus + dist));
                    }
                }

                float[] sweepLaterals = deg == 0f && lateral != 0f && isPointSafe != null
                    ? new[] { lateral, 0f }
                    : new[] { lateral };
                foreach (float sweepLateral in sweepLaterals)
                {
                    float sweepAxial = sweepLateral == 0f
                        ? (stepAxial == axial ? dist : stepAxial)
                        : stepAxial;
                    var candidate = new WoWPoint(
                        tankPos.X + dirX * sweepAxial + perpX * sweepLateral,
                        tankPos.Y + dirY * sweepAxial + perpY * sweepLateral,
                        tankPos.Z);
                    if (IsAlreadyChecked(candidate) || !IsCandidateSafe(candidate))
                        continue;
                    if (focusTargetPos.HasValue && candidate.Distance(focusTargetPos.Value) < dist)
                        continue;

                    WoWPoint? resolved = TryResolveReachable(candidate, ref sweepProbesRemaining);
                    if (!resolved.HasValue)
                        continue;

                    WoWPoint grounded = resolved.Value;
                    firstReachableCandidate ??= grounded;
                    if (lineOfSightCheck == null || !focusTargetPos.HasValue || lineOfSightCheck(grounded, focusTargetPos.Value))
                        return grounded;
                }
            }

            if (fallbackCandidate.HasValue)
                return fallbackCandidate.Value;
            return firstReachableCandidate ?? WoWPoint.Zero;
        }

        public static float ComputeAngleFromTankAxisDegrees(
            WoWPoint memberPos,
            WoWPoint bossPos,
            WoWPoint tankPos)
        {
            float tx = tankPos.X - bossPos.X;
            float ty = tankPos.Y - bossPos.Y;
            float mx = memberPos.X - bossPos.X;
            float my = memberPos.Y - bossPos.Y;
            float lt = MathF.Sqrt(tx * tx + ty * ty);
            float lm = MathF.Sqrt(mx * mx + my * my);
            if (lt < 0.25f || lm < 0.25f)
                return -1f;
            float cosA = Math.Clamp((tx * mx + ty * my) / (lt * lm), -1f, 1f);
            return MathF.Acos(cosA) * (180f / MathF.PI);
        }

        private static float ComputeAngleFromAxisDegrees(
            WoWPoint candidatePos,
            WoWPoint originPos,
            float axisAngleRadians)
        {
            float dx = candidatePos.X - originPos.X;
            float dy = candidatePos.Y - originPos.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 0.25f)
                return -1f;
            float ax = MathF.Cos(axisAngleRadians);
            float ay = MathF.Sin(axisAngleRadians);
            float cosA = Math.Clamp((dx * ax + dy * ay) / len, -1f, 1f);
            return MathF.Acos(cosA) * (180f / MathF.PI);
        }

        public static WoWPoint ComputeSideFlankStandoffPosition(
            WoWPoint bossPos,
            WoWPoint tankPos,
            float tankFacingRadians,
            float standoffDistance,
            int slotIndex,
            int totalSlotCount,
            Func<WoWPoint, WoWPoint, bool>? lineOfSightCheck = null,
            Func<WoWPoint, bool>? isPointSafe = null,
            Func<WoWPoint, WoWPoint?>? resolveReachablePoint = null,
            Func<WoWPoint, bool>? isRouteSafe = null)
        {
            float dist = Math.Clamp(standoffDistance, 16f, 24f);
            float dx = tankPos.X - bossPos.X;
            float dy = tankPos.Y - bossPos.Y;
            float tankAxisAngle = (dx * dx + dy * dy) > 0.25f
                ? MathF.Atan2(dy, dx)
                : tankFacingRadians + MathF.PI;

            float sideSign = (Math.Abs(slotIndex) % 2 == 0) ? 1f : -1f;
            float slotFan = totalSlotCount <= 2 ? 0f : ((Math.Abs(slotIndex) / 2) * 15f);
            float[] offsetsDeg = new[]
            {
                sideSign * (90f + slotFan),
                -sideSign * (90f + slotFan),
                sideSign * 75f,
                -sideSign * 75f,
                sideSign * 105f,
                -sideSign * 105f,
                sideSign * 120f,
                -sideSign * 120f,
                sideSign * 135f,
                -sideSign * 135f,
                180f,
                sideSign * 60f,
                -sideSign * 60f
            };

            WoWPoint? firstReachable = null;
            foreach (float offsetDeg in offsetsDeg)
            {
                float angle = tankAxisAngle + offsetDeg * Deg2Rad;
                var candidate = new WoWPoint(
                    bossPos.X + MathF.Cos(angle) * dist,
                    bossPos.Y + MathF.Sin(angle) * dist,
                    bossPos.Z);
                if (isPointSafe != null && !isPointSafe(candidate))
                    continue;
                WoWPoint grounded = candidate;
                if (resolveReachablePoint != null)
                {
                    WoWPoint? resolved = resolveReachablePoint(candidate);
                    if (!resolved.HasValue)
                        continue;
                    grounded = resolved.Value;
                    if (isPointSafe != null && !isPointSafe(grounded))
                        continue;
                }
                float angleFromAxis = ComputeAngleFromAxisDegrees(grounded, bossPos, tankAxisAngle);
                if (angleFromAxis < 0f || angleFromAxis <= 45f)
                    continue;
                if (isRouteSafe != null && !isRouteSafe(grounded))
                    continue;
                firstReachable ??= grounded;
                if (lineOfSightCheck == null || lineOfSightCheck(grounded, bossPos))
                    return grounded;
            }

            return firstReachable ?? WoWPoint.Zero;
        }

        private static float NormalizeSignedAngleDegrees(float radians)
        {
            float deg = (radians * (180f / MathF.PI)) % 360f;
            if (deg > 180f)
                deg -= 360f;
            else if (deg < -180f)
                deg += 360f;
            return deg;
        }

        public const int KeristraszaCrystallizeSpellId = 48179;
        public const int KeristraszaCrystalChainsSpellId = 50997;
        public const int KeristraszaIntenseColdAuraId1 = 48094;
        public const int KeristraszaIntenseColdAuraId2 = 48095;

        public static int GetIntenseColdStacks(WoWUnit? unit, out int stacks48094, out int stacks48095)
        {
            stacks48094 = 0;
            stacks48095 = 0;
            if (unit == null || !unit.IsValid)
                return 0;

            int maxStacks = 0;
            foreach (WoWAura aura in unit.GetAllAuras())
            {
                if (aura == null)
                    continue;
                int id = aura.SpellId;
                if (id == KeristraszaIntenseColdAuraId1)
                {
                    int s = (int)aura.StackCount;
                    if (s > stacks48094) stacks48094 = s;
                    if (s > maxStacks) maxStacks = s;
                }
                else if (id == KeristraszaIntenseColdAuraId2)
                {
                    int s = (int)aura.StackCount;
                    if (s > stacks48095) stacks48095 = s;
                    if (s > maxStacks) maxStacks = s;
                }
                else if (string.Equals(aura.Name, "Intense Cold", StringComparison.OrdinalIgnoreCase))
                {
                    int s = (int)aura.StackCount;
                    if (s > maxStacks) maxStacks = s;
                }
            }
            return maxStacks;
        }

        public static bool IsPlayerImmobilized(WoWUnit? unit, out string source)
        {
            source = "none";
            if (unit == null || !unit.IsValid)
                return false;

            if (unit.HasAura(KeristraszaCrystallizeSpellId) || unit.HasAura("Crystallize"))
            {
                source = "crystallize";
                return true;
            }
            if (unit.HasAura(KeristraszaCrystalChainsSpellId) || unit.HasAura("Crystal Chains"))
            {
                source = "crystal-chains";
                return true;
            }
            if ((unit.MovementFlags & ((uint)MoveFlags.Root | (uint)MoveFlags.PendingRoot)) != 0U)
            {
                source = "move-root";
                return true;
            }
            if (unit.Rooted)
            {
                source = "flag-root";
                return true;
            }
            if (unit.Stunned)
            {
                source = "flag-stun";
                return true;
            }
            if (unit.HasAuraWithMechanic(WoWSpellMechanic.Rooted) ||
                unit.HasAuraWithMechanic(WoWSpellMechanic.Frozen) ||
                unit.HasAuraWithMechanic(WoWSpellMechanic.Shackled) ||
                unit.HasAuraWithMechanic(WoWSpellMechanic.Stunned) ||
                unit.HasAuraWithMechanic(WoWSpellMechanic.Incapacitated))
            {
                source = "mechanic";
                return true;
            }
            return false;
        }

        public static bool ShouldAttemptColdDodge(
            int coldStacks,
            bool isImmobilized,
            long jumpGraceElapsedMs,
            bool jumpGraceActive)
        {
            if (isImmobilized || coldStacks < 3)
                return false;
            if (coldStacks >= 4)
                return true;
            if (jumpGraceActive && jumpGraceElapsedMs < 1000L)
                return false;
            return true;
        }

        public static WoWPoint ComputeTangentialOrbitStep(
            WoWPoint currentPos,
            WoWPoint bossPos,
            float refFacingRadians,
            float desiredRadius,
            float arcStepDistance,
            bool preferClockwise,
            bool isTank,
            Func<WoWPoint, bool>? isRouteSafe = null)
        {
            float dx = currentPos.X - bossPos.X;
            float dy = currentPos.Y - bossPos.Y;
            float distSq = dx * dx + dy * dy;
            float currentAngle = distSq > 0.0625f ? MathF.Atan2(dy, dx) : refFacingRadians;
            float signedOffsetDeg = NormalizeSignedAngleDegrees(currentAngle - refFacingRadians);
            float dir = preferClockwise ? -1f : 1f;

            var candidates = new List<WoWPoint>(6);
            if (isTank)
            {
                float radius = MathF.Sqrt(distSq) < 5.5f ? 6.5f : Math.Clamp(desiredRadius, 5.5f, 6.5f);
                float targetOffsetDeg = Math.Abs(signedOffsetDeg) > 10f
                    ? -MathF.Sign(signedOffsetDeg) * 28f
                    : dir * 28f;
                float altOffsetDeg = -MathF.Sign(targetOffsetDeg) * 28f;
                foreach (float deg in new[] { targetOffsetDeg, altOffsetDeg, targetOffsetDeg * 0.65f })
                {
                    float a = refFacingRadians + deg * Deg2Rad;
                    candidates.Add(new WoWPoint(
                        bossPos.X + MathF.Cos(a) * radius,
                        bossPos.Y + MathF.Sin(a) * radius,
                        bossPos.Z));
                }
                float pullBackRadius = MathF.Sqrt(distSq) < 5.5f ? 7.5f : 3.8f;
                candidates.Add(new WoWPoint(
                    bossPos.X + MathF.Cos(refFacingRadians) * pullBackRadius,
                    bossPos.Y + MathF.Sin(refFacingRadians) * pullBackRadius,
                    bossPos.Z));
            }
            else
            {
                float radius = Math.Clamp(desiredRadius, 15.5f, 24.0f);
                float stepDist = Math.Max(5.5f, Math.Min(arcStepDistance, radius * 1.2f));
                float deltaDeg = Math.Clamp((stepDist / radius) * (180f / MathF.PI), 16f, 38f);
                float sideSign = signedOffsetDeg < 0f ? -1f : 1f;
                float absOffset = Math.Clamp(Math.Abs(signedOffsetDeg), 55f, 125f);

                float firstTargetAbs = absOffset + dir * sideSign * deltaDeg;
                if (firstTargetAbs > 125f || firstTargetAbs < 55f)
                    firstTargetAbs = absOffset - dir * sideSign * deltaDeg;
                float secondTargetAbs = firstTargetAbs >= absOffset
                    ? absOffset - deltaDeg
                    : absOffset + deltaDeg;
                firstTargetAbs = Math.Clamp(firstTargetAbs, 55f, 125f);
                secondTargetAbs = Math.Clamp(secondTargetAbs, 55f, 125f);

                foreach (float targetAbs in new[] { firstTargetAbs, secondTargetAbs, 125f, 55f })
                {
                    float a = refFacingRadians + sideSign * targetAbs * Deg2Rad;
                    candidates.Add(new WoWPoint(
                        bossPos.X + MathF.Cos(a) * radius,
                        bossPos.Y + MathF.Sin(a) * radius,
                        bossPos.Z));
                }
                float radialShift = radius >= 20f ? 15.5f : 23.5f;
                float stayAngle = refFacingRadians + sideSign * absOffset * Deg2Rad;
                candidates.Add(new WoWPoint(
                    bossPos.X + MathF.Cos(stayAngle) * radialShift,
                    bossPos.Y + MathF.Sin(stayAngle) * radialShift,
                    bossPos.Z));
                float oppAngle = refFacingRadians - sideSign * 90f * Deg2Rad;
                candidates.Add(new WoWPoint(
                    bossPos.X + MathF.Cos(oppAngle) * radius,
                    bossPos.Y + MathF.Sin(oppAngle) * radius,
                    bossPos.Z));
            }

            float currentDist = MathF.Sqrt(distSq);
            float minMoveSq = isTank ? 2.5f * 2.5f : 4.0f * 4.0f;
            foreach (WoWPoint rawCandidate in candidates)
            {
                WoWPoint candidate = rawCandidate;
                if (!isTank && currentDist > 28.0f)
                {
                    float cdx = rawCandidate.X - currentPos.X;
                    float cdy = rawCandidate.Y - currentPos.Y;
                    float clen = MathF.Sqrt(cdx * cdx + cdy * cdy);
                    if (clen > 12.0f)
                    {
                        float scale = 12.0f / clen;
                        candidate = new WoWPoint(
                            currentPos.X + cdx * scale,
                            currentPos.Y + cdy * scale,
                            bossPos.Z);
                    }
                }
                if (!isTank && Math.Abs(signedOffsetDeg) > 50f)
                {
                    float candAngle = ComputeAngleFromAxisDegrees(candidate, bossPos, refFacingRadians);
                    if (candAngle >= 0f && candAngle <= 50f)
                        continue;
                }
                if (candidate.DistanceSqr(currentPos) < minMoveSq)
                    continue;
                if (isRouteSafe != null && !isRouteSafe(candidate))
                    continue;
                return candidate;
            }

            return WoWPoint.Zero;
        }

        /// <summary>
        /// Resolves deterministic melee and backline slot indices for the local member.
        /// </summary>
        public static (int RoleSlotIndex, int RoleCount) ResolveSubRoleSlot(
            string myName,
            SquadRole myRole,
            SquadLeaderState? leader)
        {
            if (leader == null || leader.Members == null || leader.Members.Count == 0)
                return (0, 1);

            bool isMelee = myRole == SquadRole.DpsMelee;
            bool isBackline = myRole == SquadRole.DpsRanged || myRole == SquadRole.Healer || myRole == SquadRole.HybridOffHeal;

            List<string> peers;
            if (isMelee)
            {
                peers = leader.Members
                    .Where(m => m.Role == SquadRole.DpsMelee)
                    .Select(m => m.CharacterName)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            else if (isBackline)
            {
                // Order ranged DPS slots before Healer slot so Healer lands in the center (index 2 when 2 ranged + 1 healer)
                peers = leader.Members
                    .Where(m => m.Role == SquadRole.DpsRanged || m.Role == SquadRole.Healer || m.Role == SquadRole.HybridOffHeal)
                    .OrderBy(m => m.Role == SquadRole.Healer ? 1 : 0)
                    .ThenBy(m => m.CharacterName, StringComparer.OrdinalIgnoreCase)
                    .Select(m => m.CharacterName)
                    .ToList();
            }
            else
            {
                return (0, 1);
            }

            int idx = peers.FindIndex(n => string.Equals(n, myName, StringComparison.OrdinalIgnoreCase));
            return idx >= 0 ? (idx, peers.Count) : (0, Math.Max(1, peers.Count));
        }

        /// <summary>
        /// Determines whether the squad (or local player under the active <see cref="SquadMountPolicy"/>)
        /// is allowed to mount.
        /// </summary>
        public static bool CanSquadMount(
            SquadMountPolicy policy,
            bool localCanMount,
            SquadLeaderState? leader)
        {
            if (!localCanMount)
                return false;

            switch (policy)
            {
                case SquadMountPolicy.NeverMount:
                    return false;

                case SquadMountPolicy.MountAndWaitAtCheckpoints:
                    return true;

                case SquadMountPolicy.SyncWithSlowestMember:
                default:
                    if (leader == null || leader.Members == null || leader.Members.Count == 0)
                        return localCanMount;
                    return leader.Members
                        .Where(m => m.IsConnected)
                        .All(m => m.HasTelemetry && (m.IsDead || m.IsGhost || m.CanMount));
            }
        }

        /// <summary>
        /// Mount.OnMountUp guard installed while PartyGrindBot is running so Navigator's
        /// internal StateMount does not leave non-mount squadmates behind.
        /// </summary>
        public static void HandleMountUpEvent(object? sender, MountUpEventArgs args)
        {
            if (!SquadContext.IsActive || SquadContext.ActiveSettings == null)
                return;

            var me = StyxWoW.Me;
            bool localCanMount = me != null && me.Level >= 20;
            if (!CanSquadMount(SquadContext.ActiveSettings.MountPolicy, localCanMount, SquadContext.GetLeaderStateSnapshot()))
            {
                args.Cancel = true;
            }
        }
    }
}
