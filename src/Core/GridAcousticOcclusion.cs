using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Acoustics
{
    public enum AcousticRoomSource
    {
        None = 0,
        EnclosureBus = 1,
        GasSystem = 2,
        StructuralFlood = 3
    }

    /// <summary>
    /// Queries whether the shared face between two 6-adjacent grid cells (a, b) is acoustically blocked.
    /// blockedByA is true when cell a's block seals the exit toward b; blockedByB is true when cell b's block seals entry from a.
    /// </summary>
    public delegate bool FaceBarrierQuery(Vector3I a, Vector3I b, out bool blockedByA, out bool blockedByB);

    /// <summary>
    /// Pure integer-grid acoustic enclosure flood-fill (for bases/ships with zero Air Vents where
    /// Keen's MyGridGasSystem never runs) and 6-connected Amanatides-Woo line-of-sight wall counter.
    /// Zero heap allocations when given caller-owned scratch buffers.
    /// </summary>
    public static class GridAcousticOcclusion
    {
        public const int DefaultMaxFallbackCells = 384; // 384 large-grid cells = 6,000 m3 hangar
        public const int DefaultMaxRaySteps = 24;       // 24 large-grid cells = 60 m

        static readonly Vector3I[] Neighbours6 = new[]
        {
            new Vector3I(1, 0, 0),
            new Vector3I(-1, 0, 0),
            new Vector3I(0, 1, 0),
            new Vector3I(0, -1, 0),
            new Vector3I(0, 0, 1),
            new Vector3I(0, 0, -1)
        };

        /// <summary>
        /// Bounded 6-neighbor BFS from start inside [gridMin, gridMax]. Returns true ONLY when the
        /// connected region is completely sealed by face barriers and has <= maxCells cells without
        /// escaping [gridMin, gridMax]. Populates visitedScratch with the enclosed cells on success.
        /// Produces a deterministic non-zero roomId disjoint from MyGridGasSystem's small indices.
        /// </summary>
        public static bool TryFloodEnclosedRoom(
            Vector3I start,
            Vector3I gridMin,
            Vector3I gridMax,
            int maxCells,
            FaceBarrierQuery isBlocked,
            Vector3I[] queueScratch,
            HashSet<Vector3I> visitedScratch,
            out int cellCount,
            out int roomId)
        {
            cellCount = 0;
            roomId = 0;
            if (isBlocked == null || queueScratch == null || visitedScratch == null || maxCells <= 0)
                return false;
            if (queueScratch.Length < maxCells)
                return false;

            visitedScratch.Clear();
            if (!InBounds(start, gridMin, gridMax))
                return false;

            int head = 0;
            int tail = 0;
            queueScratch[tail++] = start;
            visitedScratch.Add(start);
            Vector3I minCell = start;

            while (head < tail)
            {
                Vector3I cur = queueScratch[head++];
                for (int i = 0; i < 6; i++)
                {
                    Vector3I next = cur + Neighbours6[i];
                    // Already reached cells cannot expose a new boundary; avoid duplicate engine face queries.
                    if (visitedScratch.Contains(next))
                        continue;
                    bool ba, bb;
                    if (isBlocked(cur, next, out ba, out bb))
                        continue;

                    if (!InBounds(next, gridMin, gridMax))
                    {
                        visitedScratch.Clear();
                        return false;
                    }

                    if (tail >= maxCells)
                    {
                        visitedScratch.Clear();
                        return false;
                    }

                    visitedScratch.Add(next);
                    queueScratch[tail++] = next;
                    if (CompareLex(next, minCell) < 0)
                        minCell = next;
                }
            }

            cellCount = visitedScratch.Count;
            roomId = MakeFallbackRoomId(minCell);
            return cellCount > 0;
        }

        /// <summary>
        /// Walks a 6-connected Amanatides-Woo grid line from start to end (each step crosses exactly
        /// one cell face so diagonal walls can never be skipped) and counts distinct solid wall/door
        /// barriers crossed without double-counting entry and exit faces of the same cube.
        /// </summary>
        public static int CountWallCrossings(
            Vector3I start,
            Vector3I end,
            int maxSteps,
            FaceBarrierQuery isBlocked)
        {
            return CountWallCrossings(start, end, end, end, maxSteps, isBlocked);
        }

        /// <summary>
        /// Overload accepting the emitter block's cell footprint [emitMin..emitMax] so multi-cell
        /// airtight blocks (e.g. 1x2x1 LargeAssembler, 3x3x3 LargeReactor) do not self-occlude when
        /// entered through any cell of their own footprint, while barriers on cur's exit face still count.
        /// </summary>
        public static int CountWallCrossings(
            Vector3I start,
            Vector3I end,
            Vector3I emitMin,
            Vector3I emitMax,
            int maxSteps,
            FaceBarrierQuery isBlocked)
        {
            if (isBlocked == null || maxSteps <= 0 || start == end)
                return 0;

            int dx = end.X - start.X;
            int dy = end.Y - start.Y;
            int dz = end.Z - start.Z;

            int stepX = dx > 0 ? 1 : (dx < 0 ? -1 : 0);
            int stepY = dy > 0 ? 1 : (dy < 0 ? -1 : 0);
            int stepZ = dz > 0 ? 1 : (dz < 0 ? -1 : 0);

            int adx = dx < 0 ? -dx : dx;
            int ady = dy < 0 ? -dy : dy;
            int adz = dz < 0 ? -dz : dz;

            double tDeltaX = adx > 0 ? 1.0 / adx : double.PositiveInfinity;
            double tDeltaY = ady > 0 ? 1.0 / ady : double.PositiveInfinity;
            double tDeltaZ = adz > 0 ? 1.0 / adz : double.PositiveInfinity;

            // Start from center of start cell (0.5 offset to first cell boundary).
            double tMaxX = adx > 0 ? 0.5 * tDeltaX : double.PositiveInfinity;
            double tMaxY = ady > 0 ? 0.5 * tDeltaY : double.PositiveInfinity;
            double tMaxZ = adz > 0 ? 0.5 * tDeltaZ : double.PositiveInfinity;

            Vector3I cur = start;
            bool inSolidWall = false;
            int walls = 0;

            for (int step = 0; step < maxSteps && cur != end; step++)
            {
                Vector3I next = cur;
                if (tMaxX <= tMaxY && tMaxX <= tMaxZ)
                {
                    next.X += stepX;
                    tMaxX += tDeltaX;
                }
                else if (tMaxY <= tMaxZ)
                {
                    next.Y += stepY;
                    tMaxY += tDeltaY;
                }
                else
                {
                    next.Z += stepZ;
                    tMaxZ += tDeltaZ;
                }

                bool nextInEmitter = InBounds(next, emitMin, emitMax);
                bool blockedByCur, blockedByNext;
                if (isBlocked(cur, next, out blockedByCur, out blockedByNext))
                {
                    // Ignore blockedByNext when stepping into the emitter's own cell footprint so an airtight
                    // machine (Refinery/Assembler/Reactor) in the player's room doesn't self-occlude; a barrier
                    // on cur's exit face (e.g. closed door/window immediately in front of the emitter) still counts
                    // unless we are exiting a solid wall already counted on entry. Tracking inSolidWall prevents
                    // grazing/oblique rays stepping laterally inside a multi-block solid wall from double-counting.
                    bool nextCounts = blockedByNext && !nextInEmitter;
                    if (nextCounts)
                    {
                        if (!inSolidWall || !blockedByCur)
                        {
                            walls++;
                            inSolidWall = true;
                        }
                    }
                    else if (blockedByCur)
                    {
                        if (!inSolidWall)
                            walls++;
                        inSolidWall = false;
                    }
                    else
                    {
                        inSolidWall = false;
                    }
                }
                else
                {
                    inSolidWall = false;
                }

                // Stop once we enter the emitter's own footprint so we never walk through its back wall.
                if (nextInEmitter)
                    break;

                cur = next;
            }

            return walls;
        }

        static bool InBounds(Vector3I p, Vector3I min, Vector3I max)
        {
            return p.X >= min.X && p.X <= max.X
                && p.Y >= min.Y && p.Y <= max.Y
                && p.Z >= min.Z && p.Z <= max.Z;
        }

        static int CompareLex(Vector3I a, Vector3I b)
        {
            if (a.X != b.X) return a.X < b.X ? -1 : 1;
            if (a.Y != b.Y) return a.Y < b.Y ? -1 : 1;
            if (a.Z != b.Z) return a.Z < b.Z ? -1 : 1;
            return 0;
        }

        public static int MakeFallbackRoomId(Vector3I minCell)
        {
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)minCell.X) * 16777619u;
                h = (h ^ (uint)minCell.Y) * 16777619u;
                h = (h ^ (uint)minCell.Z) * 16777619u;
                // Bit 30 set => always positive >= 0x40000000, non-zero, disjoint from MyGridGasSystem room indices.
                return (int)(0x40000000u | (h & 0x3FFFFFFFu));
            }
        }
    }
}
