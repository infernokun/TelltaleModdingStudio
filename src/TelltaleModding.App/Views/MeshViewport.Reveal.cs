using System.Diagnostics;
using System.Numerics;
using Avalonia.OpenGL;
using TelltaleModding.Core.Meshes;
using TelltaleModding.Core.Textures;

namespace TelltaleModding.App.Views;

// The reveal: glowing particles gather on the model's surface, then the model fades in from the feet up.
// After an outfit change, pieces put on form the same way and pieces taken off break up into particles.
public partial class MeshViewport
{
    private const int ParticleFloats = 16;   // surface spot 3, offset 3, delay + size 2, bones 4, weights 4
    private const int MaxParticles = 14000;
    private const int GL_ONE = 1;

    // Timeline in seconds.
    private const float ParticleTravel = 0.6f, MeshRevealStart = 0.8f, MeshRevealLength = 0.75f,
        ParticleFadeStart = 1.15f, ParticleFadeLength = 0.6f;
    private const float RevealEnd = ParticleFadeStart + ParticleFadeLength;
    private const float ScatterEnd = 1.1f;   // when only pieces were taken off

    private int _particleProgram, _particleVao, _particleVbo, _particleCount;
    private int _pMvp, _pParams, _pSkinned, _pBones;
    private float[]? _pendingParticles;
    private readonly Stopwatch _revealClock = new();
    private bool _revealing;
    private float _revealEnd = RevealEnd;

    /// <summary>A model's rest-pose surface, enough to put particles on it.</summary>
    private sealed record Surface(Vector3[] Rest, int[] Indices, IReadOnlyList<MeshBatch>? Batches,
        IReadOnlyList<DdsImage?>? Textures, int[]? Bones, Vector4[]? Weights);

    // The model before the last SetMesh, to tell which pieces were put on or taken off.
    private Surface? _previous;

    // Batches the mesh reveal plays on. Null means all of them.
    private bool[]? _revealBatches;

    // Bottom and height of what's being revealed, for the sweep up.
    private float _revealBottom, _revealHeight = 1f;

    private Surface? CurrentSurface() =>
        _restPositions is { Length: > 0 } rest && _pendingIndices is { Length: >= 3 } indices
            ? new Surface(rest, indices, _pendingBatches, _pendingBatchTextures, _cpuBones, _cpuWeights)
            : null;

    /// <summary>
    /// Plays the particle reveal. Call after SetModel and SetSkinning. With
    /// <paramref name="changedPiecesOnly"/> it plays only on pieces the previous model didn't have,
    /// and breaks up the pieces it had that are gone, like after an outfit change.
    /// </summary>
    public void PlayReveal(bool changedPiecesOnly = false)
    {
        if (CurrentSurface() is not { } now)
            return;
        float[] particles;
        bool[]? added = null;
        if (!changedPiecesOnly)
        {
            particles = BuildParticles(now, null, scatter: false);
        }
        else
        {
            if (_previous is not { } before || now.Batches is null || before.Batches is null)
                return;
            added = MissingFrom(now, before);
            var removed = MissingFrom(before, now);
            bool anyAdded = added.Contains(true), anyRemoved = removed.Contains(true);
            if (!anyAdded && !anyRemoved)
                return;
            var incoming = anyAdded ? BuildParticles(now, added, scatter: false) : Array.Empty<float>();
            var outgoing = anyRemoved ? BuildParticles(before, removed, scatter: true) : Array.Empty<float>();
            particles = incoming.Concat(outgoing).ToArray();
            if (!anyAdded)
                added = new bool[now.Batches.Count];   // nothing to fade in
        }
        if (particles.Length == 0)
            return;

        _pendingParticles = particles;
        _revealBatches = added;
        _revealEnd = added is not null && !added.Contains(true) ? ScatterEnd : RevealEnd;
        (_revealBottom, _revealHeight) = added is null
            ? (_boundsMin.Y, _boundsMax.Y - _boundsMin.Y)
            : HeightRange(now, added) ?? (_boundsMin.Y, _boundsMax.Y - _boundsMin.Y);
        _revealHeight = Math.Max(1e-4f, _revealHeight);
        _revealing = true;
        _revealClock.Restart();
        RequestNextFrameRendering();
    }

    private void StopReveal()
    {
        _revealing = false;
        _revealBatches = null;
        _pendingParticles = null;
        _particleCount = 0;
    }

    // Batches of a model whose vertices mostly aren't in the other one.
    private static bool[] MissingFrom(Surface model, Surface other)
    {
        var batches = model.Batches!;
        var rest = model.Rest;
        var seen = new HashSet<Vector3>(other.Rest);
        var result = new bool[batches.Count];
        for (int b = 0; b < batches.Count; b++)
        {
            int lo = Math.Clamp(batches[b].MinVertex, 0, rest.Length - 1);
            int hi = Math.Clamp(batches[b].MaxVertex, lo, rest.Length - 1);
            int step = Math.Max(1, (hi - lo + 1) / 200), found = 0, looked = 0;
            for (int v = lo; v <= hi; v += step, looked++)
                if (seen.Contains(rest[v]))
                    found++;
            result[b] = found * 2 < looked;
        }
        return result;
    }

    // Lowest point and height of some batches, or null when they're flat or empty.
    private static (float Bottom, float Height)? HeightRange(Surface model, bool[] only)
    {
        if (model.Batches is not { } batches)
            return null;
        float lo = float.MaxValue, hi = float.MinValue;
        for (int b = 0; b < batches.Count && b < only.Length; b++)
        {
            if (!only[b])
                continue;
            for (int v = Math.Max(0, batches[b].MinVertex); v <= batches[b].MaxVertex && v < model.Rest.Length; v++)
            {
                lo = Math.Min(lo, model.Rest[v].Y);
                hi = Math.Max(hi, model.Rest[v].Y);
            }
        }
        return hi > lo ? (lo, hi - lo) : null;
    }

    // How much of a batch shows.
    private float BatchReveal(int b, float reveal) =>
        _revealBatches is { } only && (b >= only.Length || !only[b]) ? 1f : reveal;

    private float RevealTime => (float)_revealClock.Elapsed.TotalSeconds;

    // How much of the mesh shows, from 0 to 1.
    private float MeshReveal => _revealing ? Smooth((RevealTime - MeshRevealStart) / MeshRevealLength) : 1f;

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// Random spots on the surface, more where there's more area. Each takes the bones of its
    /// nearest corner. <paramref name="scatter"/> makes them fly off instead of in.
    /// </summary>
    private float[] BuildParticles(Surface model, bool[]? onlyBatches, bool scatter)
    {
        var (rest, indices) = (model.Rest, model.Indices);
        int triangles = indices.Length / 3;
        var share = new float[triangles];
        Array.Fill(share, onlyBatches is null ? 1f : 0f);
        if (onlyBatches is not null && model.Batches is { } parts)
        {
            for (int b = 0; b < parts.Count && b < onlyBatches.Length; b++)
            {
                if (!onlyBatches[b])
                    continue;
                int first = parts[b].StartIndex / 3;
                for (int t = first; t < first + parts[b].PrimitiveCount && t < triangles; t++)
                    share[t] = 1f;
            }
        }
        // See-through parts like hair are many stacked cards, so they get fewer particles.
        if (model.Batches is { } batches && model.Textures is { } textures)
        {
            var cutout = new Dictionary<DdsImage, bool>();
            for (int b = 0; b < batches.Count && b < textures.Count; b++)
            {
                if (textures[b] is not { } image)
                    continue;
                if (!cutout.TryGetValue(image, out bool hasAlpha))
                    cutout[image] = hasAlpha = HasMeaningfulAlpha(image);
                if (!hasAlpha)
                    continue;
                int first = batches[b].StartIndex / 3;
                for (int t = first; t < first + batches[b].PrimitiveCount && t < triangles; t++)
                    share[t] *= 0.2f;
            }
        }
        var area = new double[triangles];
        double total = 0, whole = 0;
        for (int t = 0; t < triangles; t++)
        {
            int i0 = indices[t * 3], i1 = indices[t * 3 + 1], i2 = indices[t * 3 + 2];
            if ((uint)i0 < rest.Length && (uint)i1 < rest.Length && (uint)i2 < rest.Length)
            {
                float size = Vector3.Cross(rest[i1] - rest[i0], rest[i2] - rest[i0]).Length();
                total += size * share[t];
                whole += size;
            }
            area[t] = total;
        }
        if (total <= 0)
            return Array.Empty<float>();
        // A single piece gets about the density it would have in the full reveal.
        int count = onlyBatches is null ? MaxParticles
            : (int)Math.Clamp(MaxParticles * 1.5 * total / Math.Max(whole, 1e-9), 1200, MaxParticles);
        float spread = onlyBatches is null ? 1f : 0.45f;

        var bones = model.Bones;
        var weights = model.Weights;
        bool skinned = bones is not null && weights is not null && bones.Length == rest.Length * 4 && weights.Length == rest.Length;
        var (bottom, height) = (onlyBatches is null ? null : HeightRange(model, onlyBatches))
            ?? (_boundsMin.Y, _boundsMax.Y - _boundsMin.Y);
        height = Math.Max(1e-4f, height);
        var random = new Random();
        var data = new float[count * ParticleFloats];
        for (int n = 0; n < count; n++)
        {
            int t = Array.BinarySearch(area, random.NextDouble() * total);
            t = Math.Clamp(t < 0 ? ~t : t, 0, triangles - 1);
            int i0 = indices[t * 3], i1 = indices[t * 3 + 1], i2 = indices[t * 3 + 2];
            if ((uint)i0 >= rest.Length || (uint)i1 >= rest.Length || (uint)i2 >= rest.Length)
                i0 = i1 = i2 = 0;
            float a = random.NextSingle(), b = random.NextSingle();
            if (a + b > 1f)
            {
                a = 1f - a;
                b = 1f - b;
            }
            float c = 1f - a - b;
            var spot = rest[i0] * c + rest[i1] * a + rest[i2] * b;
            int nearest = c >= a && c >= b ? i0 : a >= b ? i1 : i2;

            // Where it starts, or where it ends up when scattering. Most stay close, a few go far.
            var dir = new Vector3(random.NextSingle() * 2 - 1, random.NextSingle() * 2 - 1, random.NextSingle() * 2 - 1);
            var offset = dir * new Vector3(0.9f, 0.6f, 0.9f) * _radius * spread * (0.1f + 0.75f * MathF.Pow(random.NextSingle(), 2f));
            offset.Y += _radius * spread * 0.15f * random.NextSingle();

            // Feet first coming in, top first going out, with some spread.
            float up = Math.Clamp((spot.Y - bottom) / height, 0f, 1f);
            float delay = scatter
                ? 0.25f * (1f - up) + 0.15f * random.NextSingle()
                : 0.4f * up + 0.25f * random.NextSingle();
            float size = 0.6f + 0.8f * random.NextSingle();

            int at = n * ParticleFloats;
            data[at] = spot.X; data[at + 1] = spot.Y; data[at + 2] = spot.Z;
            data[at + 3] = offset.X; data[at + 4] = offset.Y; data[at + 5] = offset.Z;
            data[at + 6] = delay;
            data[at + 7] = scatter ? -size : size;   // negative size marks a scattering particle
            for (int k = 0; k < 4; k++)
                data[at + 8 + k] = skinned ? bones![nearest * 4 + k] : -1f;
            var w = skinned ? weights![nearest] : Vector4.Zero;
            data[at + 12] = w.X; data[at + 13] = w.Y; data[at + 14] = w.Z; data[at + 15] = w.W;
        }
        return data;
    }

    private void InitParticles(GlInterface gl)
    {
        try
        {
            _particleProgram = Compile(gl, MeshShaders.ParticleVertex, MeshShaders.ParticleFragment);
            _pMvp = gl.GetUniformLocationString(_particleProgram, "uMvp");
            _pParams = gl.GetUniformLocationString(_particleProgram, "uParticle");
            _pSkinned = gl.GetUniformLocationString(_particleProgram, "uSkinned");
            _pBones = gl.GetUniformLocationString(_particleProgram, "uBones");
            _particleVao = gl.GenVertexArray();
            _particleVbo = gl.GenBuffer();
        }
        catch (InvalidOperationException)
        {
            _particleProgram = 0;   // no particles, the model just fades in
        }
    }

    private void DeleteParticles(GlInterface gl)
    {
        if (_particleProgram == 0)
            return;
        gl.DeleteProgram(_particleProgram);
        gl.DeleteBuffer(_particleVbo);
        gl.DeleteVertexArray(_particleVao);
        _particleProgram = 0;
    }

    private unsafe void DrawParticles(GlInterface gl, CameraState camera, int height)
    {
        if (!_revealing)
            return;
        float time = RevealTime;
        if (time >= _revealEnd)
        {
            StopReveal();
            RequestNextFrameRendering();
            return;
        }
        RequestNextFrameRendering();
        if (_particleProgram == 0)
            return;

        var x = _x!;
        gl.UseProgram(_particleProgram);
        gl.BindVertexArray(_particleVao);
        if (_pendingParticles is { } pending)
        {
            _pendingParticles = null;
            _particleCount = pending.Length / ParticleFloats;
            gl.BindBuffer(GL_ARRAY_BUFFER, _particleVbo);
            fixed (float* p = pending)
                gl.BufferData(GL_ARRAY_BUFFER, new IntPtr(Math.Max(1, pending.Length) * sizeof(float)), new IntPtr(p), GL_STATIC_DRAW);
            int stride = ParticleFloats * sizeof(float);
            void Attribute(int location, int size, int offset)
            {
                gl.VertexAttribPointer(location, size, GL_FLOAT, 0, stride, new IntPtr(offset * sizeof(float)));
                gl.EnableVertexAttribArray(location);
            }
            Attribute(0, 3, 0);    // aPos: the spot on the surface
            Attribute(1, 3, 3);    // aNormal: the offset it flies in from or out to
            Attribute(2, 2, 6);    // aUv: delay and size
            Attribute(6, 4, 8);    // aBones
            Attribute(7, 4, 12);   // aWeights
        }
        if (_particleCount == 0)
        {
            gl.BindVertexArray(0);
            return;
        }

        var mvp = camera.View * camera.Projection;
        gl.UniformMatrix4fv(_pMvp, 1, false, &mvp);
        BindSkinning(gl, _pSkinned, _pBones);
        // Point size in pixels for a dot of 1.2% of the model's radius at distance 1.
        float pixels = _radius * 0.012f * height / (2f * MathF.Tan(FieldOfView * MathF.PI / 360f));
        float fade = 1f - Smooth((time - ParticleFadeStart) / ParticleFadeLength);
        x.Uniform4f(_pParams, time, pixels, fade, ParticleTravel);

        gl.Disable(GL_DEPTH_TEST);
        gl.Enable(GL_BLEND);
        x.BlendFunc(GL_SRC_ALPHA, GL_ONE);
        gl.Enable(GL_PROGRAM_POINT_SIZE);
        while (gl.GetError() != 0) { }   // point size switch is desktop GL only
        x.DrawArrays(GL_POINTS, 0, _particleCount);
        x.BlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        gl.Disable(GL_BLEND);
        gl.Enable(GL_DEPTH_TEST);
        gl.BindVertexArray(0);
    }
}
