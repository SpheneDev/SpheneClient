using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>
    /// Image primitives of the design system: async texture cache, fit/cover/stretch placement, rounding, tinting, avatars,
    /// placeholders and image backgrounds - replaces all raw ImGui.Image/AddImage usage.
    /// </summary>
    public static class Media
    {
        private sealed class TextureEntry
        {
            public Task<IDalamudTextureWrap?>? Task;
            /// <summary>
            /// Swap decode in flight - the current Task keeps serving until this lands,
            /// so updated content never flashes the placeholder; only changed bytes trigger a re-decode.
            /// </summary>
            public Task<IDalamudTextureWrap?>? Pending;
            /// <summary>Bytes the current task/pending decode was started for.</summary>
            public byte[]? Data;
            /// <summary>False while a lazy byte-resolution task has not produced its payload yet.</summary>
            public bool HasData;
            public bool Failed;
            /// <summary>Next allowed swap attempt after a failed decode - corrupt payloads must not burn a decode per frame.</summary>
            public long SwapRetryTicks;
            /// <summary>Set once the entry left the dictionary - a late prewarm must not attach a swap to a dead entry.</summary>
            public bool Retired;
            public long LastUsedTicks;
        }

        /// <summary>Animated-atlas cache slot - mirrors TextureEntry: the current task serves while a changed-byte swap decodes into Pending.</summary>
        private sealed class AnimatedEntry
        {
            public Task<AnimatedImage?>? Task;
            public Task<AnimatedImage?>? Pending;
            /// <summary>Bytes the current task/pending decode was started for.</summary>
            public byte[]? Data;
            public bool Failed;
            /// <summary>Next allowed swap attempt after a failed decode.</summary>
            public long SwapRetryTicks;
            /// <summary>Set once the entry left the dictionary.</summary>
            public bool Retired;
            public long LastUsedTicks;
        }

        private static readonly ConcurrentDictionary<string, TextureEntry> _textures = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, long> _pendingEvict = new(StringComparer.Ordinal);
        /// <summary>Short backoff after a lazy byte source produced no payload - missing downloads must not allocate one task per frame.</summary>
        private static readonly ConcurrentDictionary<string, long> _lazyRetryAfter = new(StringComparer.Ordinal);
        /// <summary>Wraps retired by content swaps - disposed after EvictDelayMs since a frame in flight may still reference them.</summary>
        private static readonly List<(Task<IDalamudTextureWrap?> Task, long Ticks)> _superseded = new();
        /// <summary>Animated atlases retired by swaps - flushed under the same lock and delay as _superseded.</summary>
        private static readonly List<(Task<AnimatedImage?> Task, long Ticks)> _supersededAnimated = new();
        private static readonly Lock _supersededLock = new();
        private const long SwapRetryDelayMs = 3000;
        private const long LazyRetryDelayMs = 5000;
        private const long LazyFailureRetryDelayMs = 60000;
        private static long _animatedDrawCount;
        /// <summary>Monotonic count of animated draws - hosts diff it per frame to detect time-dependent image content.</summary>
        internal static long AnimatedDrawCount => Interlocked.Read(ref _animatedDrawCount);
        internal static void NoteAnimatedDraw() => Interlocked.Increment(ref _animatedDrawCount);
        /// <summary>Number of texture decodes/uploads still in flight; nonzero means a later frame will show new content.</summary>
        internal static int PendingTextureCount
        {
            get
            {
                var pending = 0;
                foreach (var kv in _textures)
                {
                    if (kv.Value.Task is { IsCompleted: false }) pending++;
                    if (kv.Value.Pending is { IsCompleted: false }) pending++;
                }
                foreach (var kv in _animated)
                {
                    if (kv.Value.Task is { IsCompleted: false }) pending++;
                    if (kv.Value.Pending is { IsCompleted: false }) pending++;
                }
                return pending;
            }
        }
        private const long EvictDelayMs = 100;
        /// <summary>Soft cap on cached textures - beyond it LRU entries ride the same deferred eviction as explicit Evict calls.</summary>
        private const int MaxCachedTextures = 256;
        private static ITextureProvider? _provider;
        private static readonly Task<IDalamudTextureWrap?> NullTextureTask
            = Task.FromResult<IDalamudTextureWrap?>(null);

        /// <summary>Wires the texture provider. Called once from UiSharedService init.</summary>
        internal static void SetTextureProvider(ITextureProvider provider) => _provider = provider;

        /// <summary>Shared in-game UI icon resolved via ITextureProvider.GetFromGameIcon - safe to call every frame; null until the wrap resolves.</summary>
        public static IDalamudTextureWrap? GameIcon(uint iconId, bool hiRes = false)
        {
            if (_provider == null)
            {
                return null;
            }
            try
            {
                return _provider.TryGetFromGameIcon(new GameIconLookup(iconId, hiRes: hiRes), out var tex)
                    && tex.TryGetWrap(out var wrap, out _)
                    ? wrap
                    : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Cache-owned texture for data keyed by key - null while decoding; content-aware:
        /// changed bytes re-decode while the previous wrap keeps serving.
        /// </summary>
        public static IDalamudTextureWrap? Texture(string key, byte[] data)
        {
            FlushEvictions();
            if (_textures.TryGetValue(key, out var entry))
            {
                var cached = entry.Data;
                if (!entry.HasData
                    || cached == null
                    || ReferenceEquals(cached, data)
                    || (cached.Length == data.Length && cached.AsSpan().SequenceEqual(data)))
                {
                    return TryResolve(entry, key);
                }
                if (Environment.TickCount64 < entry.SwapRetryTicks)
                {
                    return TryResolve(entry, key);
                }
                return SwapData(key, entry, data);
            }
            return data.Length == 0 || _provider == null ? null : CreateEntry(key, data);
        }

        /// <summary>Cache-owned texture resolved lazily - dataSource only runs on a cache miss and never on the draw thread.</summary>
        public static IDalamudTextureWrap? Texture(string key, Func<byte[]?> dataSource)
            => Texture(key, () => Task.FromResult(dataSource()));

        /// <summary>Cache-owned texture resolved by an asynchronous byte source; conversion, cache reads and downloads stay off the draw thread.</summary>
        public static IDalamudTextureWrap? Texture(string key, Func<Task<byte[]?>> dataSource)
        {
            FlushEvictions();
            if (_textures.TryGetValue(key, out var entry))
            {
                return TryResolve(entry, key);
            }

            if (_provider == null)
            {
                return null;
            }
            if (_lazyRetryAfter.TryGetValue(key, out var retryAfter)
                && retryAfter > Environment.TickCount64)
            {
                return null;
            }
            _lazyRetryAfter.TryRemove(key, out _);
            return CreateLazyEntry(key, dataSource);
        }

        /// <summary>Resolves an already cached texture without invoking a lazy byte source or creating a cache entry.</summary>
        internal static IDalamudTextureWrap? TryGetCachedTexture(string key)
        {
            FlushEvictions();
            return _textures.TryGetValue(key, out var entry) ? TryResolve(entry, key) : null;
        }

        /// <summary>Fire-and-forget warm-up for profile media used by ordinary draw paths.</summary>
        internal static void Prewarm(string key, byte[] data)
            => _ = PrewarmDecode(key, data);

        /// <summary>
        /// Warms a decode ahead of the draw path so the first real frame resolves instantly; thread-safe,
        /// only inserts or queues a pending swap. A completed null result means no provider/payload or a superseded entry.
        /// </summary>
        internal static Task<IDalamudTextureWrap?> PrewarmDecode(string key, byte[] data)
        {
            if (_provider == null || data.Length == 0)
            {
                return NullTextureTask;
            }
            if (_textures.TryGetValue(key, out var entry))
            {
                var cached = entry.Data;
                if (!entry.HasData
                    || cached == null
                    || ReferenceEquals(cached, data)
                    || (cached.Length == data.Length && cached.AsSpan().SequenceEqual(data)))
                {
                    return entry.Pending ?? entry.Task ?? NullTextureTask;
                }
                Task<IDalamudTextureWrap?> next;
                try
                {
                    next = StartDecode(data);
                }
                catch (Exception ex)
                {
                    LogError(ex, $"Media: failed to start texture prewarm swap for {key}");
                    return NullTextureTask;
                }
                lock (entry)
                {
                    if (entry.Retired)
                    {
                        Supersede(next);
                        return next;
                    }
                    Supersede(entry.Pending);
                    entry.Pending = next;
                    entry.Data = data;
                    entry.HasData = true;
                }
                return next;
            }
            var created = new TextureEntry { Data = data, HasData = true, LastUsedTicks = Environment.TickCount64 };
            if (!_textures.TryAdd(key, created))
            {
                return _textures.TryGetValue(key, out var existing)
                    ? existing.Pending ?? existing.Task ?? NullTextureTask
                    : NullTextureTask;
            }
            try
            {
                created.Task = StartDecode(data);
            }
            catch (Exception ex)
            {
                created.Failed = true;
                _textures.TryRemove(key, out _);
                LogError(ex, $"Media: failed to start texture prewarm for {key}");
            }
            return created.Task ?? NullTextureTask;
        }

        private static IDalamudTextureWrap? CreateEntry(string key, byte[] data)
        {
            var entry = new TextureEntry { Data = data, HasData = true, LastUsedTicks = Environment.TickCount64 };
            _textures[key] = entry;
            TrimCapacity();
            try
            {
                entry.Task = StartDecode(data);
            }
            catch (Exception ex)
            {
                entry.Failed = true;
                LogError(ex, $"Media: failed to start texture creation for {key}");
                return null;
            }
            return TryResolve(entry, key);
        }

        /// <summary>
        /// Lazy cache entries resolve byte sources off the draw thread. A missing payload retires the entry so later
        /// frames can retry naturally once a download or cache write completes.
        /// </summary>
        private static IDalamudTextureWrap? CreateLazyEntry(string key, Func<Task<byte[]?>> dataSource)
        {
            var entry = new TextureEntry { LastUsedTicks = Environment.TickCount64 };
            _textures[key] = entry;
            TrimCapacity();
            entry.Task = ResolveAndDecodeAsync(key, entry, dataSource);
            return TryResolve(entry, key);
        }

        private static async Task<IDalamudTextureWrap?> ResolveAndDecodeAsync(
            string key, TextureEntry entry, Func<Task<byte[]?>> dataSource)
        {
            byte[]? data;
            try
            {
                data = await Task.Run(dataSource).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogError(ex, $"Media: failed to read image data for {key}");
                RetireLazyEntry(key, entry, LazyFailureRetryDelayMs);
                return null;
            }
            if (data == null || data.Length == 0)
            {
                RetireLazyEntry(key, entry, LazyRetryDelayMs);
                return null;
            }
            lock (entry)
            {
                if (entry.Retired)
                {
                    return null;
                }
                entry.Data = data;
                entry.HasData = true;
            }
            return await StartDecode(data).ConfigureAwait(false);
        }

        private static void RetireLazyEntry(string key, TextureEntry entry, long retryDelayMs)
        {
            lock (entry)
            {
                entry.Retired = true;
            }
            if (_textures.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                _textures.TryRemove(key, out _);
                _lazyRetryAfter[key] = Environment.TickCount64 + retryDelayMs;
            }
        }

        /// <summary>Content swap on a live key - new bytes decode as Pending while the previous wrap keeps serving.</summary>
        private static IDalamudTextureWrap? SwapData(string key, TextureEntry entry, byte[] data)
        {
            Task<IDalamudTextureWrap?> next;
            try
            {
                next = StartDecode(data);
            }
            catch (Exception ex)
            {
                LogError(ex, $"Media: failed to start texture swap for {key}");
                return TryResolve(entry, key);
            }
            lock (entry)
            {
                if (entry.Retired)
                {
                    // Eviction won the race - park the fresh decode so its wrap still gets disposed.
                    Supersede(next);
                    return null;
                }
                Supersede(entry.Pending);
                entry.Pending = next;
                entry.Data = data;
                entry.HasData = true;
            }
            return TryResolve(entry, key);
        }

        private static Task<IDalamudTextureWrap?> StartDecode(byte[] data)
            => Task.Run(async () => IsWebP(data)
                ? await TranscodeToPngAsync(data).ConfigureAwait(false)
                : (IDalamudTextureWrap?)await _provider!.CreateFromImageAsync(data).ConfigureAwait(false));

        private static void Supersede(Task<IDalamudTextureWrap?>? task)
        {
            if (task == null)
            {
                return;
            }
            lock (_supersededLock)
            {
                _superseded.Add((task, Environment.TickCount64));
            }
        }

        /// <summary>RIFF/WEBP magic check - the provider's stb decoder cannot read WebP but community uploads encode exactly that.</summary>
        private static bool IsWebP(byte[] data)
            => data.Length > 12
                && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
                && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';

        /// <summary>ImageSharp decodes WebP - re-encode to PNG once inside the cache-owned task so the transcode cost is paid once per key.</summary>
        private static async Task<IDalamudTextureWrap?> TranscodeToPngAsync(byte[] data)
        {
            using var image = SixLabors.ImageSharp.Image.Load<Rgba32>(data);
            using var stream = new MemoryStream();
            await image.SaveAsPngAsync(stream).ConfigureAwait(false);
            return await _provider!.CreateFromImageAsync(stream.ToArray()).ConfigureAwait(false);
        }

        private static IDalamudTextureWrap? TryResolve(TextureEntry entry, string key)
        {
            lock (entry)
            {
                if (entry.Retired)
                {
                    // Entry left the dictionary - never serve a stale/disposed handle.
                    return null;
                }
                var pending = entry.Pending;
                if (pending != null)
                {
                    if (pending.IsCompletedSuccessfully)
                    {
                        var retired = entry.Task;
                        entry.Task = pending;
                        entry.Pending = null;
                        entry.Failed = false;
                        Supersede(retired);
                    }
                    else if (pending.IsCompleted)
                    {
                        entry.Pending = null;
                        entry.SwapRetryTicks = Environment.TickCount64 + SwapRetryDelayMs;
                        LogError(pending.Exception ?? new Exception("texture decode failed"),
                            $"Media: texture swap decode failed for {key}");
                    }
                }
            }
            var task = entry.Task;
            if (task == null || entry.Failed)
            {
                return null;
            }
            if (task.IsCompletedSuccessfully)
            {
                entry.LastUsedTicks = Environment.TickCount64;
                return task.Result;
            }
            if (task.IsFaulted)
            {
                entry.Failed = true;
                LogError(task.Exception ?? new Exception("texture decode failed"),
                    $"Media: texture decode failed for {key}");
            }
            return null;
        }

        /// <summary>
        /// Drops the oldest entries past MaxCachedTextures via deferred eviction - queued wraps are disposed by FlushEvictions,
        /// never mid-draw.
        /// </summary>
        private static void TrimCapacity()
        {
            var excess = _textures.Count - MaxCachedTextures;
            if (excess <= 0)
            {
                return;
            }
            foreach (var kv in _textures.OrderBy(kv => kv.Value.LastUsedTicks).Take(excess))
            {
                _pendingEvict[kv.Key] = Environment.TickCount64;
            }
        }

        /// <summary>
        /// Evicts a cached texture -
        /// disposal deferred since a wrap recorded into the current frame must stay alive until the renderer consumed it;
        /// timestamp-based because callers may evict off the UI thread.
        /// </summary>
        public static void Evict(string key)
        {
            _pendingEvict[key] = Environment.TickCount64;
        }

        /// <summary>Disposes wraps whose eviction delay elapsed - called lazily from the texture entry points; swap-retired wraps ride the same delay.</summary>
        private static void FlushEvictions()
        {
            FlushSuperseded();
            if (_pendingEvict.IsEmpty)
            {
                return;
            }
            var now = Environment.TickCount64;
            foreach (var kv in _pendingEvict)
            {
                if (now - kv.Value < EvictDelayMs || !_pendingEvict.TryRemove(kv.Key, out _))
                {
                    continue;
                }
                if (_textures.TryRemove(kv.Key, out var entry))
                {
                    Task<IDalamudTextureWrap?>? orphan;
                    lock (entry)
                    {
                        entry.Retired = true;
                        orphan = entry.Pending;
                        entry.Pending = null;
                    }
                    var current = entry.Task;
                    if (current is { IsCompleted: false } inFlight)
                    {
                        // Lazy byte resolution may finish after eviction - its successful wrap still needs ownership.
                        Supersede(inFlight);
                    }
                    else if (current is { IsCompletedSuccessfully: true } t
                        && t.Result != null)
                    {
                        t.Result.Dispose();
                    }
                    // A swap decode abandoned mid-flight still finishes - park it on the deferred list.
                    Supersede(orphan);
                }
                if (_animated.TryRemove(kv.Key, out var anim))
                {
                    Task<AnimatedImage?>? orphan;
                    lock (anim)
                    {
                        anim.Retired = true;
                        orphan = anim.Pending;
                        anim.Pending = null;
                    }
                    var currentAnimated = anim.Task;
                    if (currentAnimated is { IsCompleted: false } inFlightAnimated)
                    {
                        SupersedeAnimated(inFlightAnimated);
                    }
                    else if (currentAnimated is { IsCompletedSuccessfully: true } at)
                    {
                        at.Result?.Dispose();
                    }
                    SupersedeAnimated(orphan);
                }
            }
        }

        /// <summary>Disposes swap-retired wraps and atlases once their delay elapsed and the decode finished.</summary>
        private static void FlushSuperseded()
        {
            if (_superseded.Count == 0 && _supersededAnimated.Count == 0)
            {
                return;
            }
            var now = Environment.TickCount64;
            lock (_supersededLock)
            {
                for (var i = _superseded.Count - 1; i >= 0; i--)
                {
                    var (task, ticks) = _superseded[i];
                    if (now - ticks < EvictDelayMs || !task.IsCompleted)
                    {
                        continue;
                    }
                    if (task.IsCompletedSuccessfully && task.Result != null)
                    {
                        task.Result.Dispose();
                    }
                    _superseded.RemoveAt(i);
                }
                for (var i = _supersededAnimated.Count - 1; i >= 0; i--)
                {
                    var (task, ticks) = _supersededAnimated[i];
                    if (now - ticks < EvictDelayMs || !task.IsCompleted)
                    {
                        continue;
                    }
                    if (task.IsCompletedSuccessfully)
                    {
                        task.Result?.Dispose();
                    }
                    _supersededAnimated.RemoveAt(i);
                }
            }
        }

        /// <summary>Animated image stored as a frame atlas in a single wrap - FrameIndexAt picks the frame; use with AnimatedInRect for UV mapping.</summary>
        public sealed class AnimatedImage : IDisposable
        {
            public required IDalamudTextureWrap Atlas { get; init; }
            public required int FrameCount { get; init; }
            public required int FrameWidth { get; init; }
            public required int FrameHeight { get; init; }
            /// <summary>Atlas grid layout - frames tile column-major to stay under the GPU max-dimension bound.</summary>
            public required int AtlasColumns { get; init; }
            public required int AtlasRows { get; init; }
            public required IReadOnlyList<float> Durations { get; init; }
            public float TotalDuration { get; init; }

            /// <summary>Whether more than one frame exists (false = static image).</summary>
            public bool IsAnimated => FrameCount > 1;

            /// <summary>Frame index for time seconds, looping.</summary>
            public int FrameIndexAt(double time)
            {
                if (!IsAnimated || TotalDuration <= 0f)
                {
                    return 0;
                }
                var t = time % TotalDuration;
                var acc = 0f;
                for (var i = 0; i < Durations.Count; i++)
                {
                    acc += Durations[i];
                    if (t < acc)
                    {
                        return i;
                    }
                }
                return 0;
            }

            public void Dispose() => Atlas.Dispose();
        }

        private static readonly ConcurrentDictionary<string, AnimatedEntry> _animated
            = new(StringComparer.Ordinal);
        /// <summary>Animated decode saturates a whole core per job - a full picker grid decodes in waves instead of hitching the render thread.</summary>
        private static readonly SemaphoreSlim _decodeSlots = new(2, 2);
        private const int MaxAnimatedFrames = 48;
        private const int MaxAnimatedDimension = 512;
        /// <summary>D3D11 hard texture bound - a horizontal strip of 48 x ~400px frames overflows it, so the atlas tiles into a grid.</summary>
        private const int MaxAtlasDimension = 16384;
        private const int GradientCornerSegments = 8;

        /// <summary>
        /// Fills the rounded rect with a four-corner bilinear gradient via a vertex-colored triangle fan (+1px alpha fringe) -
        /// unlike the 2x2 texture path the blend spans the rect exactly.
        /// </summary>
        public static void FillRoundedGradient(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            Vector4 topLeft, Vector4 topRight, Vector4 bottomRight, Vector4 bottomLeft,
            float rounding, ImDrawFlags flags = ImDrawFlags.RoundCornersAll)
        {
            var size = max - min;
            if (size.X <= 0f || size.Y <= 0f)
            {
                return;
            }
            var r = MathF.Min(rounding, MathF.Min(size.X, size.Y) * 0.5f);
            var uvWhite = ImGui.GetFontTexUvWhitePixel();

            const int ringCount = GradientCornerSegments * 4;
            Span<Vector2> ring = stackalloc Vector2[ringCount];
            var n = 0;
            n = AppendGradientArc(ring, n, min, new Vector2(r, r), MathF.PI, r,
                flags.HasFlag(ImDrawFlags.RoundCornersTopLeft));
            n = AppendGradientArc(ring, n, new Vector2(max.X, min.Y), new Vector2(-r, r),
                -MathF.PI * 0.5f, r, flags.HasFlag(ImDrawFlags.RoundCornersTopRight));
            n = AppendGradientArc(ring, n, max, new Vector2(-r, -r), 0f, r,
                flags.HasFlag(ImDrawFlags.RoundCornersBottomRight));
            AppendGradientArc(ring, n, new Vector2(min.X, max.Y), new Vector2(r, -r),
                MathF.PI * 0.5f, r, flags.HasFlag(ImDrawFlags.RoundCornersBottomLeft));

            var center = (min + max) * 0.5f;
            var invW = 1f / size.X;
            var invH = 1f / size.Y;
            uint Shade(Vector2 p)
            {
                var tx = Math.Clamp((p.X - min.X) * invW, 0f, 1f);
                var ty = Math.Clamp((p.Y - min.Y) * invH, 0f, 1f);
                return ColorUtils.ToU32(Vector4.Lerp(
                    Vector4.Lerp(topLeft, topRight, tx),
                    Vector4.Lerp(bottomLeft, bottomRight, tx), ty));
            }

            drawList.PrimReserve(ringCount * 9, 1 + ringCount * 2);
            var baseVtx = (int)drawList.VtxCurrentIdx;
            drawList.PrimWriteVtx(center, uvWhite, Shade(center));
            for (var k = 0; k < ringCount; k++)
            {
                var p = ring[k];
                var dir = p - center;
                var len = dir.Length();
                var outer = len > 0.001f ? p + dir * (1f / len) : p;
                var col = Shade(p);
                drawList.PrimWriteVtx(p, uvWhite, col);
                drawList.PrimWriteVtx(outer, uvWhite, col & 0x00FFFFFFu);
            }
            for (var k = 0; k < ringCount; k++)
            {
                var inner1 = (ushort)(baseVtx + 1 + k * 2);
                var inner2 = (ushort)(baseVtx + 1 + ((k + 1) % ringCount) * 2);
                var outer1 = (ushort)(inner1 + 1);
                var outer2 = (ushort)(inner2 + 1);
                drawList.PrimWriteIdx((ushort)baseVtx);
                drawList.PrimWriteIdx(inner1);
                drawList.PrimWriteIdx(inner2);
                drawList.PrimWriteIdx(inner1);
                drawList.PrimWriteIdx(outer1);
                drawList.PrimWriteIdx(inner2);
                drawList.PrimWriteIdx(inner2);
                drawList.PrimWriteIdx(outer1);
                drawList.PrimWriteIdx(outer2);
            }
        }

        private static int AppendGradientArc(Span<Vector2> ring, int i, Vector2 corner,
            Vector2 centerOffset, float startAngle, float r, bool rounded)
        {
            for (var s = 0; s < GradientCornerSegments; s++)
            {
                if (!rounded)
                {
                    ring[i++] = corner;
                    continue;
                }
                var a = startAngle + MathF.PI * 0.5f * (s / (float)GradientCornerSegments);
                ring[i++] = corner + centerOffset
                    + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
            }
            return i;
        }

        /// <summary>
        /// Cache-owned animated texture for data (GIF/WebP;
        /// static images decode to one frame) composited into an atlas grid off the UI thread. Content-aware like Texture:
        /// changed bytes decode as a pending swap.
        /// </summary>
        public static AnimatedImage? Animated(string key, byte[] data)
        {
            FlushEvictions();
            if (_animated.TryGetValue(key, out var entry))
            {
                var cached = entry.Data;
                if (cached == null
                    || ReferenceEquals(cached, data)
                    || (cached.Length == data.Length && cached.AsSpan().SequenceEqual(data)))
                {
                    return TryResolveAnimated(entry, key);
                }
                if (Environment.TickCount64 < entry.SwapRetryTicks)
                {
                    return TryResolveAnimated(entry, key);
                }
                return SwapAnimatedData(key, entry, data);
            }
            return data.Length == 0 || _provider == null ? null : CreateAnimatedEntry(key, data);
        }

        /// <summary>Warms an animated decode ahead of the draw path - off-thread safe like Prewarm; identical bytes no-op.</summary>
        internal static void PrewarmAnimated(string key, byte[] data)
        {
            if (_provider == null || data.Length == 0)
            {
                return;
            }
            if (_animated.TryGetValue(key, out var entry))
            {
                var cached = entry.Data;
                if (cached == null
                    || ReferenceEquals(cached, data)
                    || (cached.Length == data.Length && cached.AsSpan().SequenceEqual(data)))
                {
                    return;
                }
                Task<AnimatedImage?>? next = null;
                try
                {
                    next = Task.Run(() => DecodeAnimatedAsync(data));
                }
                catch (Exception ex)
                {
                    LogError(ex, $"Media: failed to start animated prewarm swap for {key}");
                    return;
                }
                lock (entry)
                {
                    if (entry.Retired)
                    {
                        SupersedeAnimated(next);
                        return;
                    }
                    SupersedeAnimated(entry.Pending);
                    entry.Pending = next;
                    entry.Data = data;
                }
                return;
            }
            var created = new AnimatedEntry { Data = data, LastUsedTicks = Environment.TickCount64 };
            if (!_animated.TryAdd(key, created))
            {
                return;
            }
            try
            {
                created.Task = Task.Run(() => DecodeAnimatedAsync(data));
            }
            catch (Exception ex)
            {
                created.Failed = true;
                _animated.TryRemove(key, out _);
                LogError(ex, $"Media: failed to start animated prewarm for {key}");
            }
        }

        private static AnimatedImage? CreateAnimatedEntry(string key, byte[] data)
        {
            var entry = new AnimatedEntry { Data = data, LastUsedTicks = Environment.TickCount64 };
            _animated[key] = entry;
            try
            {
                entry.Task = Task.Run(() => DecodeAnimatedAsync(data));
            }
            catch (Exception ex)
            {
                entry.Failed = true;
                LogError(ex, $"Media: failed to start animated decode for {key}");
                return null;
            }
            return TryResolveAnimated(entry, key);
        }

        /// <summary>Content swap on a live animated key - new bytes decode as Pending while the previous atlas keeps animating.</summary>
        private static AnimatedImage? SwapAnimatedData(string key, AnimatedEntry entry, byte[] data)
        {
            Task<AnimatedImage?> next;
            try
            {
                next = Task.Run(() => DecodeAnimatedAsync(data));
            }
            catch (Exception ex)
            {
                LogError(ex, $"Media: failed to start animated swap for {key}");
                return TryResolveAnimated(entry, key);
            }
            lock (entry)
            {
                if (entry.Retired)
                {
                    SupersedeAnimated(next);
                    return null;
                }
                SupersedeAnimated(entry.Pending);
                entry.Pending = next;
                entry.Data = data;
            }
            return TryResolveAnimated(entry, key);
        }

        private static void SupersedeAnimated(Task<AnimatedImage?>? task)
        {
            if (task == null)
            {
                return;
            }
            lock (_supersededLock)
            {
                _supersededAnimated.Add((task, Environment.TickCount64));
            }
        }

        private static AnimatedImage? TryResolveAnimated(AnimatedEntry entry, string key)
        {
            lock (entry)
            {
                if (entry.Retired)
                {
                    return null;
                }
                var pending = entry.Pending;
                if (pending != null)
                {
                    if (pending.IsCompletedSuccessfully && pending.Result != null)
                    {
                        var retired = entry.Task;
                        entry.Task = pending;
                        entry.Pending = null;
                        entry.Failed = false;
                        SupersedeAnimated(retired);
                    }
                    else if (pending.IsCompleted)
                    {
                        entry.Pending = null;
                        entry.SwapRetryTicks = Environment.TickCount64 + SwapRetryDelayMs;
                    }
                }
            }
            var task = entry.Task;
            if (task == null || entry.Failed)
            {
                return null;
            }
            if (task.IsCompletedSuccessfully)
            {
                entry.LastUsedTicks = Environment.TickCount64;
                return task.Result;
            }
            if (task.IsFaulted)
            {
                entry.Failed = true;
                LogError(task.Exception ?? new Exception("animated decode failed"),
                    $"Media: animated decode failed for {key}");
            }
            return null;
        }

        /// <summary>Draws the current animation frame into [min,max] with fit mode, tint and rounding; time defaults to ImGui.GetTime.</summary>
        public static void AnimatedInRect(ImDrawListPtr drawList, AnimatedImage anim,
            Vector2 min, Vector2 max, ImageFit fit = ImageFit.Cover, Vector4? tint = null,
            float rounding = 0f, double? time = null,
            ImDrawFlags corners = ImDrawFlags.RoundCornersAll)
        {
            NoteAnimatedDraw();
            var idx = anim.FrameIndexAt(time ?? ImGui.GetTime());
            FitRect(min, max, new Vector2(anim.FrameWidth, anim.FrameHeight), fit,
                out var rectMin, out var rectMax, out var uv0, out var uv1);
            var col = idx % anim.AtlasColumns;
            var row = idx / anim.AtlasColumns;
            var cellU = 1f / anim.AtlasColumns;
            var cellV = 1f / anim.AtlasRows;
            var au0 = new Vector2((col + uv0.X) * cellU, (row + uv0.Y) * cellV);
            var au1 = new Vector2((col + uv1.X) * cellU, (row + uv1.Y) * cellV);
            var tintU32 = tint.HasValue ? ColorUtils.ToU32(tint.Value) : ImGui.GetColorU32(Vector4.One);
            if (rounding > 0.5f)
            {
                drawList.AddImageRounded(anim.Atlas.Handle, rectMin, rectMax, au0, au1,
                    tintU32, rounding, corners);
            }
            else
            {
                drawList.AddImage(anim.Atlas.Handle, rectMin, rectMax, au0, au1, tintU32);
            }
        }

        /// <summary>Composites all frames (GIF disposal applied) into one atlas.</summary>
        private static async Task<AnimatedImage?> DecodeAnimatedAsync(byte[] data)
        {
            await _decodeSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                using var image = IsWebp(data)
                    ? await SixLabors.ImageSharp.Formats.Webp.WebpDecoder.Instance
                        .DecodeAsync<Rgba32>(
                            new SixLabors.ImageSharp.Formats.Webp.WebpDecoderOptions
                            {
                                BackgroundColorHandling = SixLabors.ImageSharp.Formats
                                    .Webp.BackgroundColorHandling.Ignore,
                            },
                            new MemoryStream(data, writable: false))
                        .ConfigureAwait(false)
                    : SixLabors.ImageSharp.Image.Load<Rgba32>(data);
                var frameWidth = image.Width;
                var frameHeight = image.Height;
                if (frameWidth <= 0 || frameHeight <= 0
                    || frameWidth > MaxAnimatedDimension || frameHeight > MaxAnimatedDimension)
                {
                    return null;
                }

                var frameCount = Math.Clamp(image.Frames.Count, 1, MaxAnimatedFrames);
                var durations = new float[frameCount];
                // A horizontal strip overflows the 16384px bound for wide media x many frames - tile into a grid.
                var columns = Math.Min(frameCount,
                    Math.Max(1, MaxAtlasDimension / frameWidth));
                var rows = (frameCount + columns - 1) / columns;
                using var atlas = new Image<Rgba32>(columns * frameWidth,
                    rows * frameHeight);
                var framePixels = new Rgba32[frameWidth * frameHeight];
                for (var i = 0; i < frameCount; i++)
                {
                    var frame = image.Frames[i];
                    durations[i] = FrameDelaySeconds(frame);
                    frame.CopyPixelDataTo(framePixels);
                    var xOffset = (i % columns) * frameWidth;
                    var yOffset = (i / columns) * frameHeight;
                    atlas.ProcessPixelRows(accessor =>
                    {
                        for (var y = 0; y < frameHeight; y++)
                        {
                            framePixels.AsSpan(y * frameWidth, frameWidth)
                                .CopyTo(accessor.GetRowSpan(yOffset + y)
                                    .Slice(xOffset, frameWidth));
                        }
                    });
                }

                using var stream = new MemoryStream();
                await atlas.SaveAsPngAsync(stream).ConfigureAwait(false);
                var wrap = await _provider!.CreateFromImageAsync(stream.ToArray()).ConfigureAwait(false);
                var total = 0f;
                foreach (var d in durations) total += d;
                return new AnimatedImage
                {
                    Atlas = wrap,
                    FrameCount = frameCount,
                    FrameWidth = frameWidth,
                    FrameHeight = frameHeight,
                    AtlasColumns = columns,
                    AtlasRows = rows,
                    Durations = durations,
                    TotalDuration = total,
                };
            }
            catch (Exception ex)
            {
                LogError(ex, "Media: animated image decode failed");
                return null;
            }
            finally
            {
                _decodeSlots.Release();
            }
        }

        private static bool IsWebp(byte[] d)
            => d.Length >= 12
               && d[0] == (byte)'R' && d[1] == (byte)'I'
               && d[2] == (byte)'F' && d[3] == (byte)'F'
               && d[8] == (byte)'W' && d[9] == (byte)'E'
               && d[10] == (byte)'B' && d[11] == (byte)'P';

        private static float FrameDelaySeconds(ImageFrame<Rgba32> frame)
        {
            var gif = frame.Metadata.GetGifMetadata();
            if (gif != null && gif.FrameDelay > 0)
            {
                return MathF.Max(0.02f, gif.FrameDelay / 100f);
            }
            var webp = frame.Metadata.GetWebpMetadata();
            if (webp != null && webp.FrameDelay > 0)
            {
                return MathF.Max(0.02f, webp.FrameDelay / 1000f);
            }
            return 0.1f;
        }

        /// <summary>Computes the destination rect and UV range for imageSize inside the boxMin/boxMax box.</summary>
        public static void FitRect(Vector2 boxMin, Vector2 boxMax, Vector2 imageSize, ImageFit fit,
            out Vector2 rectMin, out Vector2 rectMax, out Vector2 uv0, out Vector2 uv1)
        {
            uv0 = Vector2.Zero;
            uv1 = Vector2.One;
            var boxSize = boxMax - boxMin;
            if (imageSize.X <= 0f || imageSize.Y <= 0f || boxSize.X <= 0f || boxSize.Y <= 0f)
            {
                rectMin = boxMin;
                rectMax = boxMax;
                return;
            }

            if (fit == ImageFit.Stretch)
            {
                rectMin = boxMin;
                rectMax = boxMax;
                return;
            }

            var imageAspect = imageSize.X / imageSize.Y;
            var boxAspect = boxSize.X / boxSize.Y;

            if (fit == ImageFit.Fit)
            {
                var drawn = imageAspect > boxAspect
                    ? new Vector2(boxSize.X, boxSize.X / imageAspect)
                    : new Vector2(boxSize.Y * imageAspect, boxSize.Y);
                var offset = (boxSize - drawn) * 0.5f;
                rectMin = boxMin + offset;
                rectMax = rectMin + drawn;
                return;
            }

            // Cover: keep the box rect and crop the UVs on the overflowing axis.
            rectMin = boxMin;
            rectMax = boxMax;
            if (imageAspect > boxAspect)
            {
                var visible = boxAspect / imageAspect;
                var crop = (1f - visible) * 0.5f;
                uv0 = new Vector2(crop, 0f);
                uv1 = new Vector2(1f - crop, 1f);
            }
            else
            {
                var visible = imageAspect / boxAspect;
                var crop = (1f - visible) * 0.5f;
                uv0 = new Vector2(0f, crop);
                uv1 = new Vector2(1f, 1f - crop);
            }
        }

        /// <summary>
        /// Draws wrap into [min,max] with fit mode, optional tint, rounding and border;
        /// corners selects which corners rounding applies to; zoom scales the sampled region without touching layout.
        /// </summary>
        public static void ImageInRect(ImDrawListPtr drawList, IDalamudTextureWrap wrap,
            Vector2 min, Vector2 max, ImageFit fit = ImageFit.Fit, Vector4? tint = null,
            float rounding = 0f, bool border = false,
            ImDrawFlags corners = ImDrawFlags.RoundCornersAll, float zoom = 1f)
        {
            FitRect(min, max, new Vector2(wrap.Width, wrap.Height), fit,
                out var rectMin, out var rectMax, out var uv0, out var uv1);
            if (zoom > 1.0001f)
            {
                var k = 1f - 1f / zoom;
                var mid = (uv0 + uv1) * 0.5f;
                uv0 = Vector2.Lerp(uv0, mid, k);
                uv1 = Vector2.Lerp(uv1, mid, k);
            }
            var tintU32 = tint.HasValue
                ? ColorUtils.ToU32(tint.Value)
                : ImGui.GetColorU32(Vector4.One);
            if (rounding > 0.5f)
            {
                drawList.AddImageRounded(wrap.Handle, rectMin, rectMax, uv0, uv1,
                    tintU32, rounding, corners);
            }
            else
            {
                drawList.AddImage(wrap.Handle, rectMin, rectMax, uv0, uv1, tintU32);
            }
            if (border)
            {
                drawList.AddRect(rectMin, rectMax, ColorUtils.ToU32(Colors.Border with { W = 0.5f }),
                    rounding, corners, MathF.Max(1f, SpheneUI.Scale));
            }
        }

        /// <summary>Inline image at the cursor reserving size - renders Placeholder while wrap is null.</summary>
        public static void Image(IDalamudTextureWrap? wrap, Vector2 size, ImageFit fit = ImageFit.Fit,
            Vector4? tint = null, Space? rounding = null, bool border = false)
        {
            var pos = ImGui.GetCursorScreenPos();
            ImGui.Dummy(size);
            var max = pos + size;
            var r = rounding?.Scaled ?? Metrics.SwatchRadius(MathF.Min(size.X, size.Y));
            if (wrap == null)
            {
                PlaceholderInRect(ImGui.GetWindowDrawList(), pos, max, r, border);
                return;
            }
            ImageInRect(ImGui.GetWindowDrawList(), wrap, pos, max, fit, tint, r, border);
            Lint.CheckBounds("Media.Image");
        }

        /// <summary>Atlas/sprite image with explicit UVs.</summary>
        public static void Sprite(ImTextureID handle, Vector2 size, Vector2 uv0, Vector2 uv1,
            Vector4? tint = null)
        {
            var pos = ImGui.GetCursorScreenPos();
            ImGui.Dummy(size);
            var tintU32 = tint.HasValue ? ColorUtils.ToU32(tint.Value) : uint.MaxValue;
            ImGui.GetWindowDrawList().AddImage(handle, pos, pos + size, uv0, uv1, tintU32);
            Lint.CheckBounds("Media.Sprite");
        }

        /// <summary>Atlas/sprite image with explicit UVs drawn into a caller-owned rect - the drawList counterpart of Sprite.</summary>
        public static void SpriteInRect(ImDrawListPtr drawList, ImTextureID handle,
            Vector2 min, Vector2 max, Vector2 uv0, Vector2 uv1, Vector4? tint = null)
        {
            var tintU32 = tint.HasValue ? ColorUtils.ToU32(tint.Value) : uint.MaxValue;
            drawList.AddImage(handle, min, max, uv0, uv1, tintU32);
        }

        /// <summary>Rounded-corner variant of ImageInRect for tile cells.</summary>
        public static void ImageRoundedInRect(ImDrawListPtr drawList, IDalamudTextureWrap wrap,
            Vector2 min, Vector2 max, float rounding, Vector4? tint = null)
        {
            var tintU32 = tint.HasValue ? ColorUtils.ToU32(tint.Value) : uint.MaxValue;
            drawList.AddImageRounded(wrap.Handle, min, max, Vector2.Zero, Vector2.One,
                tintU32, rounding);
        }

        /// <summary>
        /// Texture drawn as a quad rotated radians around the rect's center - the icon-tilt for brand-mark surfaces;
        /// angle 0 renders a regular rect.
        /// </summary>
        public static void ImageQuadInRect(ImDrawListPtr drawList, IDalamudTextureWrap wrap,
            Vector2 min, Vector2 max, float radians, Vector4? tint = null)
        {
            var c = (min + max) * 0.5f;
            var cos = MathF.Cos(radians);
            var sin = MathF.Sin(radians);
            var hw = (max.X - min.X) * 0.5f;
            var hh = (max.Y - min.Y) * 0.5f;
            Vector2 Rot(float x, float y)
                => new(c.X + x * cos - y * sin, c.Y + x * sin + y * cos);
            var tintU32 = tint.HasValue ? ColorUtils.ToU32(tint.Value) : uint.MaxValue;
            drawList.AddImageQuad(wrap.Handle,
                Rot(-hw, -hh), Rot(hw, -hh), Rot(hw, hh), Rot(-hw, hh),
                Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY, tintU32);
        }

        /// <summary>
        /// Circular avatar image - cover-cropped, bordered, centered placeholder glyph while unavailable;
        /// always circles so decorations rely on fixed edge positions.
        /// </summary>
        public static void Avatar(IDalamudTextureWrap? wrap, float size, Vector4? tint = null,
            FontAwesomeIcon placeholderIcon = FontAwesomeIcon.User)
        {
            var pos = ImGui.GetCursorScreenPos();
            var box = new Vector2(size, size);
            ImGui.Dummy(box);
            var max = pos + box;
            var rounding = size * 0.5f;
            var drawList = ImGui.GetWindowDrawList();
            if (wrap == null)
            {
                PlaceholderInRect(drawList, pos, max, rounding, border: true, icon: placeholderIcon);
                return;
            }
            ImageInRect(drawList, wrap, pos, max, ImageFit.Cover, tint, rounding, border: true);
            Lint.CheckBounds("Media.Avatar");
        }

        /// <summary>Discord-style presence badge on a circular avatar's lower-right edge - dark ring plus colored core; fixed 45-degree position.</summary>
        public static void PresenceDot(ImDrawListPtr drawList, Vector2 avatarPos,
            float avatarSize, Vector4 color)
        {
            var dotR = MathF.Max(4.5f * Scale, avatarSize * 0.14f);
            var center = avatarPos + new Vector2(avatarSize * 0.8536f);
            drawList.AddCircleFilled(center, dotR + 2f * Scale,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Vector4.Zero, 0.75f)));
            drawList.AddCircleFilled(center, dotR, ColorUtils.ToU32(color));
        }

        /// <summary>Themed placeholder block for a missing or still-loading image.</summary>
        public static void Placeholder(Vector2 size, FontAwesomeIcon icon = FontAwesomeIcon.Image)
        {
            var pos = ImGui.GetCursorScreenPos();
            ImGui.Dummy(size);
            PlaceholderInRect(ImGui.GetWindowDrawList(), pos, pos + size,
                Metrics.SwatchRadius(MathF.Min(size.X, size.Y)), border: true, icon: icon);
        }

        /// <summary>Placeholder rendering into an explicit rect.</summary>
        public static void PlaceholderInRect(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            float rounding = 0f, bool border = true, FontAwesomeIcon icon = FontAwesomeIcon.Image)
        {
            var fill = Colors.FrameBg with { W = 0.6f };
            drawList.AddRectFilled(min, max, ColorUtils.ToU32(fill), rounding);
            var glyph = icon.ToIconString();
            using (Icons.PushFont())
            {
                var glyphSize = ImGui.CalcTextSize(glyph);
                var center = min + (max - min) * 0.5f;
                drawList.AddText(center - glyphSize * 0.5f,
                    ColorUtils.ToU32(Colors.TextMuted with { W = 0.55f }), glyph);
            }
            if (border)
            {
                drawList.AddRect(min, max, ColorUtils.ToU32(Colors.Border with { W = 0.3f }),
                    rounding, ImDrawFlags.RoundCornersAll, MathF.Max(1f, SpheneUI.Scale));
            }
        }

        /// <summary>
        /// Image background behind content - reserves size (or content width with height), paints the image with optional scrim,
        /// then renders the content on top.
        /// </summary>
        public static void ImageBackground(IDalamudTextureWrap? wrap, Action content,
            float height, ImageFit fit = ImageFit.Cover, Vector4? tint = null,
            Vector4? scrim = null, Space? rounding = null, Space? padding = null)
        {
            if (Layout.InChannelSplit)
            {
                Layout.ChannelSplitFallback(nameof(ImageBackground), "imagebg", content);
                return;
            }

            var scale = SpheneUI.Scale;
            var pos = ImGui.GetCursorScreenPos();
            var width = ImGui.GetContentRegionAvail().X;
            var size = new Vector2(width, height);
            var max = pos + size;
            var r = rounding?.Scaled ?? 8f * scale;
            var pad = padding?.Scaled ?? Spacing.CardPadding.Scaled;

            var drawList = ImGui.GetWindowDrawList();
            using var splitScope = new Layout.ChannelSplitGuard(drawList);
            drawList.ChannelsSetCurrent(1);

            ImGui.SetCursorScreenPos(pos + new Vector2(pad, pad));
            using (ImRaii.Group())
            {
                content();
            }

            drawList.ChannelsSetCurrent(0);
            if (wrap != null)
            {
                if (r > 0.5f)
                {
                    drawList.PushClipRect(pos, max, true);
                }
                ImageInRect(drawList, wrap, pos, max, fit, tint);
                var scrimColor = scrim ?? new Vector4(0f, 0f, 0f, 0.35f);
                drawList.AddRectFilled(pos, max, ColorUtils.ToU32(scrimColor), r);
                if (r > 0.5f)
                {
                    drawList.PopClipRect();
                }
                drawList.AddRect(pos, max, ColorUtils.ToU32(Colors.Border with { W = 0.4f }),
                    r, ImDrawFlags.RoundCornersAll, MathF.Max(1f, scale));
            }
            else
            {
                PlaceholderInRect(drawList, pos, max, r, border: true);
            }

            ImGui.SetCursorScreenPos(pos + new Vector2(0f, size.Y));
        }
    }
}
