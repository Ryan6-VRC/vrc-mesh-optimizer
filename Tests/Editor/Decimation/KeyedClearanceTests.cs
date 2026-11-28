using System;
using System.Linq;
using NUnit.Framework;
using Ryan6Vrc.MeshOptimizer.Core.Clearance;
using Ryan6Vrc.MeshOptimizer.Core.Decimation;
using Unity.Collections;
using Unity.Mathematics;
using static Ryan6Vrc.MeshOptimizer.Tests.Decimation.LayerFixtures;

namespace Ryan6Vrc.MeshOptimizer.Tests.Decimation
{
    // A layer a key carries somewhere else: a blush decal stowed inside the head that its key lifts onto the cheek. At rest
    // the two pieces have a wide gap and the rest rule lets either move far through it; keyed, the decal sits a millimetre
    // over the skin, and what was far is through. The rule held in every frame keeps them apart there too.
    public class KeyedClearanceTests
    {
        const float Gap = 0.001f;
        const float Stowed = 0.008f;
        static readonly float[] Levels = { 0.0005f, 0.001f, 0.002f, 0.004f };

        /// <summary>
        /// One mesh of two pieces: the skin tube, and a layer tube whose rest radius is <paramref name="rest"/> and whose one
        /// frame carries each of its vertices to <paramref name="keyed"/>; <paramref name="skinVertices"/> splits them.
        /// </summary>
        static MeshBuilder SkinAndKeyedLayer(Func<float, float, float> rest, Func<float, float, float> keyed, out int skinVertices)
        {
            var b = SkinTube();
            skinVertices = b.VertexCount;
            Tube(56, 36, Length, rest, 0.5f, b);
            var target = LayerTube(keyed);
            var frame = b.AddFrame();
            for (var i = 0; i < target.VertexCount; i++)
            {
                var d = target.Positions[i] - b.Positions[skinVertices + i];
                if (math.lengthsq(d) > 0f) frame[skinVertices + i] = d;
            }
            return b;
        }

        static float CrossingInCut(MeshBuilder b, int skinVertices, CollapseSequence seq, float level, int frame)
        {
            var p = b.PositionsIn(frame);
            using var cut = seq.Cut(level > 0f ? Fixtures.CutAtError(seq, level) : 0, Allocator.Persistent);
            var tris = Fixtures.ToArray(cut.Triangles);
            return CrossingLength(p, tris.Where(t => t.x < skinVertices).ToArray(), p, tris.Where(t => t.x >= skinVertices).ToArray());
        }

        static Func<DecimationSettings, DecimationSettings> Keys(bool on) => s =>
        {
            s.Clearance.Keyed = on;
            return s;
        };

        static string Cm(float[] lengths) => string.Join(", ", lengths.Select(x => (x * 100).ToString("0.0")));

        [Test]
        public void ALayerAKeyCarriesOntoTheSkin_CrossesItKeyedWithTheRestRule_AndNotWithKeys()
        {
            var b = SkinAndKeyedLayer((a, y) => Skin(a, y) - Stowed, Over(Gap), out var skinVertices);
            using var scene = new Scene();
            scene.Add(b);
            scene.BuildSurface();
            Assert.That(scene.Layers[0].Distinct().Count(), Is.EqualTo(2), "one mesh, two pieces");
            Assert.That(CrossingLength(b.PositionsIn(0), b.Triangles.Where(t => t.x < skinVertices).ToArray(), b.PositionsIn(0), b.Triangles.Where(t => t.x >= skinVertices).ToArray()),
                Is.Zero, "the source pieces do not cross keyed");

            using var restOnly = scene.Decimate(0, true, out var restStats, Keys(false));
            using var keyed = scene.Decimate(0, true, out var keyedStats, Keys(true));
            var keyedOff = Levels.Select(l => CrossingInCut(b, skinVertices, restOnly, l, 0)).ToArray();
            var keyedOn = Levels.Select(l => CrossingInCut(b, skinVertices, keyed, l, 0)).ToArray();
            var restOn = Levels.Select(l => CrossingInCut(b, skinVertices, keyed, l, -1)).ToArray();
            TestContext.WriteLine($"keyed crossing, rest rule only: {Cm(keyedOff)} cm (refused {restStats.Refused}); with keys: {Cm(keyedOn)} cm (refused {keyedStats.Refused}); at rest with keys: {Cm(restOn)} cm");

            Assert.That(keyedOff.Max(), Is.GreaterThan(0.01f), "held at rest alone, the pieces cross where the key brings them together");
            Assert.That(keyedOn, Is.All.Zero, "held in the frame too, they do not cross keyed");
            Assert.That(restOn, Is.All.Zero, "nor at rest");
        }

        // The keyed rule's price: the layer a key carries onto the skin costs about what the same layer costs standing there
        // at rest, where the rest rule already holds it.
        [Test]
        public void ALayerAKeyCarriesOntoTheSkin_CostsAboutWhatItCostsStandingThere()
        {
            var keyedMesh = SkinAndKeyedLayer((a, y) => Skin(a, y) - Stowed, Over(Gap), out _);
            var standing = SkinTube();
            Tube(56, 36, Length, Over(Gap), 0.5f, standing);
            using var a = new Scene();
            a.Add(keyedMesh);
            a.BuildSurface();
            using var b = new Scene();
            b.Add(standing);
            b.BuildSurface();
            using var keyed = a.Decimate(0, true, out _);
            using var still = b.Decimate(0, true, out _);
            var tk = Levels.Select(l => keyed.TriangleCountAt(Fixtures.CutAtError(keyed, l))).ToArray();
            var ts = Levels.Select(l => still.TriangleCountAt(Fixtures.CutAtError(still, l))).ToArray();
            TestContext.WriteLine($"triangles keyed {string.Join(", ", tk)}; standing {string.Join(", ", ts)}");
            for (var i = 0; i < Levels.Length; i++)
                Assert.That(tk[i], Is.LessThanOrEqualTo(ts[i] * 1.15f), $"at {Levels[i] * 1000} mm");
        }

        // A key that carries both pieces together leaves their gap as it was, so the frame refuses nothing the rest rule allows.
        [Test]
        public void AKeyCarryingBothPiecesTogether_CostsNothing()
        {
            var b = SkinTube();
            Tube(56, 36, Length, Over(Gap), 0.5f, b);
            using var plain = new Scene();
            plain.Add(b);
            plain.BuildSurface();
            using var restOnly = plain.Decimate(0, true, out _, Keys(false));

            var frame = b.AddFrame();
            for (var i = 0; i < b.VertexCount; i++) frame[i] = new float3(0f, 0.004f, 0f);
            using var scene = new Scene();
            scene.Add(b);
            scene.BuildSurface();
            using var keyed = scene.Decimate(0, true, out _, Keys(true));
            var tr = Levels.Select(l => restOnly.TriangleCountAt(Fixtures.CutAtError(restOnly, l))).ToArray();
            var tk = Levels.Select(l => keyed.TriangleCountAt(Fixtures.CutAtError(keyed, l))).ToArray();
            TestContext.WriteLine($"triangles without the key {string.Join(", ", tr)}; with it {string.Join(", ", tk)}");
            for (var i = 0; i < Levels.Length; i++)
                Assert.That(tk[i], Is.LessThanOrEqualTo(tr[i] * 1.01f + 2), $"at {Levels[i] * 1000} mm");
        }

        // A frame that moves one piece where no other comes within the reach has nothing to keep clear of: no surface, and
        // the sequence is the one recorded without keys.
        [Test]
        public void AKeyOnALoneSheet_HasNoSurface_AndChangesNothing()
        {
            var b = SkinTube();
            var frame = b.AddFrame();
            for (var i = 0; i < b.VertexCount; i += 3) frame[i] = new float3(0f, 0f, 0.002f);
            using var scene = new Scene();
            scene.Add(b);
            scene.BuildSurface();
            using (var mesh = b.Build())
            using (var live = new NativeArray<bool>(Enumerable.Repeat(true, mesh.Triangles.Length).ToArray(), Allocator.Persistent))
            {
                using var keyed = KeyedClearance.Measure(mesh, live, scene.Layers[0], ClearanceSettings.Default.Reach, 1e-5f, Allocator.Persistent);
                Assert.That(keyed.Frames, Is.Zero);
            }
            using var off = scene.Decimate(0, true, out _, Keys(false));
            using var on = scene.Decimate(0, true, out _, Keys(true));
            Assert.That(on.Length, Is.EqualTo(off.Length));
            Assert.That(Enumerable.Range(0, off.Records.Length).All(i => off.Records[i].Equals(on.Records[i])), Is.True);
        }
    }
}
