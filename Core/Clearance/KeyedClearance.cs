using System;
using Ryan6Vrc.MeshOptimizer.Core.Geometry;
using Ryan6Vrc.MeshOptimizer.Core.Model;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Ryan6Vrc.MeshOptimizer.Core.Clearance
{
    /// <summary>
    /// One mesh's layers as each live shape frame leaves them: per frame, a clearance surface over where the frame acts, and
    /// per source vertex there, its clearance in that frame. Where a frame acts is every triangle it moves, at its keyed
    /// position, and every triangle of the mesh within the reach of one of those, where it stands in that frame. A frame
    /// whose region holds a single layer has nothing to keep clear of and no surface.
    ///
    /// The rest rule reads two layers' gap where they stand at rest, and a key that moves one of them brings it somewhere
    /// else: a decal stowed inside the head that a key carries out onto the cheek, an eyelid a blink closes over the eye.
    /// Decimation holds each collapse to its share of the gap in every frame here as at rest (CollapseEngine's
    /// KeyedClearanceHolds).
    ///
    /// Limits: only the mesh's own layers stand in a frame's surface, since other meshes move with it only through the
    /// configurations they share, so one layer moved against another renderer's is held at rest alone; a triangle beyond
    /// the reach of every triangle a frame moves is held at rest alone in it.
    /// </summary>
    internal struct KeyedClearance : IDisposable
    {
        /// <summary>Every frame's surface, one after another; <see cref="FrameRange"/> says where each lies.</summary>
        [ReadOnly] internal NativeArray<TreeNode> Nodes;
        [ReadOnly] internal NativeArray<TreePrim> Prims;
        [ReadOnly] internal NativeArray<int> PrimLayer;
        [ReadOnly] internal NativeArray<int> NodeLayer;
        [ReadOnly] internal NativeArray<float> PrimClearance;
        [ReadOnly] internal NativeArray<float> NodeClearance;
        /// <summary>Per frame of the mesh: x, y the first node and the node count of its surface; z, w the same for its prims. Zero counts for a frame with no surface.</summary>
        [ReadOnly] internal NativeArray<int4> FrameRange;
        /// <summary>
        /// Per source vertex, length VertexCount + 1: the frames whose surface it is in are Frame[Start[v] .. Start[v + 1]),
        /// ascending, its clearance in each in Vertex, and the least clearance of its triangles there in Star.
        /// </summary>
        [ReadOnly] public NativeArray<int> Start;
        [ReadOnly] public NativeArray<int> Frame;
        [ReadOnly] public NativeArray<float> Vertex;
        [ReadOnly] public NativeArray<float> Star;
        public float Reach;
        /// <summary>Frames with a surface.</summary>
        public int Frames;

        public bool IsCreated => Start.IsCreated;
        public bool Active => Frames > 0;

        /// <summary>None: every array empty, so a job that must hold one when the rule is off or the mesh has no frames can.</summary>
        internal static KeyedClearance None(Allocator allocator) => new KeyedClearance
        {
            Nodes = new NativeArray<TreeNode>(0, allocator),
            Prims = new NativeArray<TreePrim>(0, allocator),
            PrimLayer = new NativeArray<int>(0, allocator),
            NodeLayer = new NativeArray<int>(0, allocator),
            PrimClearance = new NativeArray<float>(0, allocator),
            NodeClearance = new NativeArray<float>(0, allocator),
            FrameRange = new NativeArray<int4>(0, allocator),
            Start = new NativeArray<int>(0, allocator),
            Frame = new NativeArray<int>(0, allocator),
            Vertex = new NativeArray<float>(0, allocator),
            Star = new NativeArray<float>(0, allocator),
        };

        /// <summary>Frame f's surface, as views into the arrays here; empty when f has none.</summary>
        public ClearanceSurface Surface(int f)
        {
            var r = FrameRange[f];
            return new ClearanceSurface
            {
                Nodes = Nodes.GetSubArray(r.x, r.y),
                NodeLayer = NodeLayer.GetSubArray(r.x, r.y),
                NodeClearance = NodeClearance.GetSubArray(r.x, r.y),
                Prims = Prims.GetSubArray(r.z, r.w),
                PrimLayer = PrimLayer.GetSubArray(r.z, r.w),
                PrimClearance = PrimClearance.GetSubArray(r.z, r.w),
                Reach = Reach,
            };
        }

        public void Dispose()
        {
            if (Nodes.IsCreated) Nodes.Dispose();
            if (Prims.IsCreated) Prims.Dispose();
            if (PrimLayer.IsCreated) PrimLayer.Dispose();
            if (NodeLayer.IsCreated) NodeLayer.Dispose();
            if (PrimClearance.IsCreated) PrimClearance.Dispose();
            if (NodeClearance.IsCreated) NodeClearance.Dispose();
            if (FrameRange.IsCreated) FrameRange.Dispose();
            if (Start.IsCreated) Start.Dispose();
            if (Frame.IsCreated) Frame.Dispose();
            if (Vertex.IsCreated) Vertex.Dispose();
            if (Star.IsCreated) Star.Dispose();
        }

        /// <summary>
        /// <paramref name="live"/> is per triangle: false for one decimation drops. <paramref name="triangleLayer"/> is per
        /// triangle, its layer, below 0 for one that stands in no surface. A delta at or below <paramref name="epsilon"/>
        /// moves nothing, as in the topology decimation reads deltas from.
        /// </summary>
        public static KeyedClearance Measure(in EvalMesh mesh, NativeArray<bool> live, NativeArray<int> triangleLayer, float reach, float epsilon, Allocator allocator)
        {
            var vertexCount = mesh.Positions.Length;
            var triangleCount = mesh.Triangles.Length;
            var frameCount = mesh.Frames.IsCreated ? mesh.Frames.Length : 0;
            var result = new KeyedClearance { Reach = reach };
            using var nodes = new NativeList<TreeNode>(Allocator.Persistent);
            using var prims = new NativeList<TreePrim>(Allocator.Persistent);
            using var primLayer = new NativeList<int>(Allocator.Persistent);
            using var nodeLayer = new NativeList<int>(Allocator.Persistent);
            using var primClearance = new NativeList<float>(Allocator.Persistent);
            using var nodeClearance = new NativeList<float>(Allocator.Persistent);
            using var entries = new NativeList<Entry>(Allocator.Persistent);
            // Written element by element, which a using variable forbids, so allocated and freed in the try below.
            var keyed = default(NativeArray<float3>);
            var moved = default(NativeArray<bool>);
            using var movedTriangle = new NativeArray<bool>(triangleCount, Allocator.Persistent);
            using var region = new NativeArray<bool>(triangleCount, Allocator.Persistent);
            using var outside = new NativeArray<bool>(triangleCount, Allocator.Persistent);
            using var liveRegion = new NativeArray<bool>(triangleCount, Allocator.Persistent);
            using var one = new NativeArray<int>(triangleCount, Allocator.Persistent);
            try
            {
                keyed = new NativeArray<float3>(mesh.Positions, Allocator.Persistent);
                moved = new NativeArray<bool>(vertexCount, Allocator.Persistent);
                result.FrameRange = new NativeArray<int4>(frameCount, allocator);
                var eps2 = epsilon * epsilon;
                for (var f = 0; f < frameCount; f++)
                {
                    var fr = mesh.Frames[f];
                    var any = false;
                    for (var i = fr.DeltaStart; i < fr.DeltaStart + fr.DeltaCount; i++)
                    {
                        var d = mesh.Deltas[i];
                        if (d.Vertex < 0 || d.Vertex >= vertexCount || math.lengthsq(d.Delta) <= eps2) continue;
                        keyed[d.Vertex] = mesh.Positions[d.Vertex] + d.Delta;
                        moved[d.Vertex] = true;
                        any = true;
                    }
                    if (any && MeasureFrame(f, mesh.Triangles, live, triangleLayer, reach, keyed, moved, movedTriangle, region, outside, liveRegion, one,
                            nodes, prims, primLayer, nodeLayer, primClearance, nodeClearance, entries, out var range))
                    {
                        result.FrameRange[f] = range;
                        result.Frames++;
                    }
                    for (var i = fr.DeltaStart; i < fr.DeltaStart + fr.DeltaCount; i++)
                    {
                        var v = mesh.Deltas[i].Vertex;
                        if (v < 0 || v >= vertexCount) continue;
                        keyed[v] = mesh.Positions[v];
                        moved[v] = false;
                    }
                }
                result.Nodes = new NativeArray<TreeNode>(nodes.AsArray(), allocator);
                result.Prims = new NativeArray<TreePrim>(prims.AsArray(), allocator);
                result.PrimLayer = new NativeArray<int>(primLayer.AsArray(), allocator);
                result.NodeLayer = new NativeArray<int>(nodeLayer.AsArray(), allocator);
                result.PrimClearance = new NativeArray<float>(primClearance.AsArray(), allocator);
                result.NodeClearance = new NativeArray<float>(nodeClearance.AsArray(), allocator);
                result.Start = new NativeArray<int>(vertexCount + 1, allocator);
                result.Frame = new NativeArray<int>(entries.Length, allocator);
                result.Vertex = new NativeArray<float>(entries.Length, allocator);
                result.Star = new NativeArray<float>(entries.Length, allocator);
                // Entries arrive frame by frame, so a stable sort by vertex leaves each vertex's frames ascending.
                new IndexJob { Entries = entries.AsArray(), Start = result.Start, Frame = result.Frame, Vertex = result.Vertex, Star = result.Star }.Run();
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
            finally
            {
                if (keyed.IsCreated) keyed.Dispose();
                if (moved.IsCreated) moved.Dispose();
            }
        }

        struct Entry
        {
            public int Vertex, Frame;
            public float Clearance, Star;
        }

        /// <summary>Frame f's region, surface and field, appended to the lists; false, appending nothing, when its region holds one layer.</summary>
        static bool MeasureFrame(int f, NativeArray<int3> triangles, NativeArray<bool> live, NativeArray<int> triangleLayer, float reach,
            NativeArray<float3> keyed, NativeArray<bool> moved, NativeArray<bool> movedTriangle, NativeArray<bool> region, NativeArray<bool> outside,
            NativeArray<bool> liveRegion, NativeArray<int> one,
            NativeList<TreeNode> nodes, NativeList<TreePrim> prims, NativeList<int> primLayer, NativeList<int> nodeLayer,
            NativeList<float> primClearance, NativeList<float> nodeClearance, NativeList<Entry> entries, out int4 range)
        {
            range = default;
            var anyMoved = false;
            for (var t = 0; t < triangles.Length; t++)
            {
                var tri = triangles[t];
                // A triangle naming a vertex out of range draws nothing and stands in no surface, so it is in no region.
                var valid = triangleLayer[t] >= 0 && math.all(tri >= 0) && math.all(tri < keyed.Length);
                movedTriangle[t] = valid && (moved[tri.x] || moved[tri.y] || moved[tri.z]);
                outside[t] = !movedTriangle[t];
                anyMoved |= movedTriangle[t];
            }
            if (!anyMoved) return false;

            // What the frame moves, as one layer, to find what lies within the reach of it.
            using (var movedSurface = ClearanceSurface.Build(new[] { new ClearanceLayerSource { Positions = keyed, Triangles = triangles, TriangleLayer = one, Excluded = outside } },
                       reach, Allocator.Persistent))
            {
                new RegionJob { Surface = movedSurface, Positions = keyed, Triangles = triangles, TriangleLayer = triangleLayer, Moved = movedTriangle, Reach = reach, Region = region }
                    .Schedule(triangles.Length, 128).Complete();
            }
            var first = int.MinValue;
            var mixed = false;
            for (var t = 0; t < triangles.Length; t++)
            {
                outside[t] = !region[t];
                // A triangle the frame leaves without area stands in no surface, so it has no gap of its own to measure there.
                liveRegion[t] = region[t] && live[t] && HasArea(keyed, triangles[t]);
                if (!region[t]) continue;
                if (first == int.MinValue) first = triangleLayer[t];
                else if (triangleLayer[t] != first) mixed = true;
            }
            if (!mixed) return false;

            using var surface = ClearanceSurface.Build(new[] { new ClearanceLayerSource { Positions = keyed, Triangles = triangles, TriangleLayer = triangleLayer, Excluded = outside } },
                reach, Allocator.Persistent);
            using var field = ClearanceField.Measure(keyed, triangles, liveRegion, new ClearanceInput { Surface = surface, TriangleLayer = triangleLayer }, reach,
                Allocator.Persistent, out _);
            if (surface.Prims.Length == 0) return false;
            range = new int4(nodes.Length, surface.Nodes.Length, prims.Length, surface.Prims.Length);
            nodes.AddRange(surface.Nodes);
            nodeLayer.AddRange(surface.NodeLayer);
            nodeClearance.AddRange(surface.NodeClearance);
            prims.AddRange(surface.Prims);
            primLayer.AddRange(surface.PrimLayer);
            primClearance.AddRange(surface.PrimClearance);
            new EntryJob { Frame = f, Triangles = triangles, LiveRegion = liveRegion, Vertex = field.Vertex, Star = field.Star, Entries = entries }.Run();
            return true;
        }

        static bool HasArea(NativeArray<float3> positions, int3 tri) =>
            math.lengthsq(math.cross(positions[tri.y] - positions[tri.x], positions[tri.z] - positions[tri.x])) > 0f;

        /// <summary>A triangle is in the frame's region when the frame moves it or it lies within the reach of one the frame moves.</summary>
        [BurstCompile(CompileSynchronously = true)]
        struct RegionJob : IJobParallelFor
        {
            public ClearanceSurface Surface;
            [ReadOnly] public NativeArray<float3> Positions;
            [ReadOnly] public NativeArray<int3> Triangles;
            [ReadOnly] public NativeArray<int> TriangleLayer;
            [ReadOnly] public NativeArray<bool> Moved;
            public float Reach;
            public NativeArray<bool> Region;

            public void Execute(int t)
            {
                var tri = Triangles[t];
                if (Moved[t] || TriangleLayer[t] < 0 || math.any(tri < 0) || math.any(tri >= Positions.Length))
                {
                    Region[t] = Moved[t];
                    return;
                }
                // The moved surface is all one layer, 0, and no node is mixed, so a layer no prim carries skips none of it.
                Region[t] = Surface.TriangleClearance(Positions[tri.x], Positions[tri.y], Positions[tri.z], int.MinValue, Reach) < Reach;
            }
        }

        /// <summary>Appends an entry for each vertex of a live triangle in the region, once, in vertex order.</summary>
        [BurstCompile(CompileSynchronously = true)]
        struct EntryJob : IJob
        {
            public int Frame;
            [ReadOnly] public NativeArray<int3> Triangles;
            [ReadOnly] public NativeArray<bool> LiveRegion;
            [ReadOnly] public NativeArray<float> Vertex;
            [ReadOnly] public NativeArray<float> Star;
            public NativeList<Entry> Entries;

            public void Execute()
            {
                var seen = new NativeArray<bool>(Vertex.Length, Allocator.Temp);
                for (var t = 0; t < Triangles.Length; t++)
                {
                    if (!LiveRegion[t]) continue;
                    var tri = Triangles[t];
                    seen[tri.x] = true;
                    seen[tri.y] = true;
                    seen[tri.z] = true;
                }
                for (var v = 0; v < seen.Length; v++)
                    if (seen[v]) Entries.Add(new Entry { Vertex = v, Frame = Frame, Clearance = Vertex[v], Star = Star[v] });
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        struct IndexJob : IJob
        {
            [ReadOnly] public NativeArray<Entry> Entries;
            public NativeArray<int> Start;
            public NativeArray<int> Frame;
            public NativeArray<float> Vertex;
            public NativeArray<float> Star;

            public void Execute()
            {
                for (var i = 0; i < Entries.Length; i++) Start[Entries[i].Vertex + 1]++;
                for (var v = 0; v + 1 < Start.Length; v++) Start[v + 1] += Start[v];
                var cursor = new NativeArray<int>(Start.Length, Allocator.Temp);
                NativeArray<int>.Copy(Start, cursor, Start.Length);
                for (var i = 0; i < Entries.Length; i++)
                {
                    var e = Entries[i];
                    var at = cursor[e.Vertex]++;
                    Frame[at] = e.Frame;
                    Vertex[at] = e.Clearance;
                    Star[at] = e.Star;
                }
            }
        }
    }
}
