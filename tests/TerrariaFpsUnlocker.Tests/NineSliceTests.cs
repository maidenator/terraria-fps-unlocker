using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class NineSliceTests
{
    public struct Color { public uint PackedValue { get; set; } }
    public struct Corners { public Color TopLeftColor, TopRightColor, BottomLeftColor, BottomRightColor; }
    public struct Sprite { public Vector4 Source, Destination; public Vector2 Origin; public Corners Colors; public float Rotation; public int Effects; }
    public struct Layer { public int Length, NextSprite, Tail; }
    public struct Slice { public int Start, Length, Next; }
    public sealed class Texture { }
    public sealed class Tile { public bool Inactive, Shine; }
    public sealed class Info
    {
        public Tile tileCache = new();
        public ushort typeCache;
        public Texture drawTexture = new();
        public short tileFrameX, tileFrameY;
        public int addFrX, addFrY, tileSpriteEffect;
        public Vector3[] colorSlices = new Vector3[9];
    }

    // Independent reference allocator mirroring the reviewed power-of-two slice
    // policy. The x86 smoke check additionally exercises Terraria's real allocator.
    public sealed class Batch(bool layered, int capacity)
    {
        public Sprite[] _spriteDataQueue = new Sprite[capacity];
        public Texture[] _spriteTextures = new Texture[capacity];
        public Layer[] _batches = new Layer[32];
        public Slice[] _batchData = new Slice[256];
        public bool _layeredSortingEnabled = layered;
        public int _currentBatchIndex, _queuedSpriteCount;
        public int Calls;
        private int _sliceCount, _batchCount;
        private uint? _nextLayer = 7;
        private (Texture? Texture, uint Layer) _current;
        private readonly Dictionary<(Texture, uint), int> _lookup = new();

        public void SetLayer(uint layer) => _nextLayer = layer;
        public int GetNextSpriteIndex(Texture texture)
        {
            Calls++;
            if (!_layeredSortingEnabled)
            {
                if (_queuedSpriteCount >= _spriteDataQueue.Length) Array.Resize(ref _spriteDataQueue, _spriteDataQueue.Length * 2);
                if (_queuedSpriteCount >= _spriteTextures.Length) Array.Resize(ref _spriteTextures, _spriteTextures.Length * 2);
                _spriteTextures[_queuedSpriteCount] = texture;
                return _queuedSpriteCount++;
            }
            uint layer = _nextLayer ?? (_current.Texture == texture ? _current.Layer : _current.Layer + 1);
            if (_current.Texture != texture || _current.Layer != layer)
            {
                var key = (texture, layer);
                if (!_lookup.TryGetValue(key, out _currentBatchIndex))
                {
                    _currentBatchIndex = _batchCount++;
                    _lookup.Add(key, _currentBatchIndex);
                    int head = Allocate(2);
                    _batches[_currentBatchIndex] = new Layer { Tail = head, NextSprite = _batchData[head].Start };
                }
                _current = key;
            }
            _nextLayer = null;
            ref Layer batch = ref _batches[_currentBatchIndex];
            if (batch.Length >= 2 && (batch.Length & (batch.Length - 1)) == 0)
            {
                int next = Allocate(batch.Length);
                _batchData[batch.Tail].Next = next;
                batch.Tail = next;
                batch.NextSprite = _batchData[next].Start;
            }
            batch.Length++;
            return batch.NextSprite++;
        }

        private int Allocate(int length)
        {
            int result = _sliceCount++;
            _batchData[result] = new Slice { Start = _queuedSpriteCount, Length = length };
            _queuedSpriteCount += length;
            while (_queuedSpriteCount > _spriteDataQueue.Length) Array.Resize(ref _spriteDataQueue, _spriteDataQueue.Length * 2);
            return result;
        }
    }

    private delegate void QueueNine(Batch batch, Vector2 position, Info info, Vector3[] lights, Vector3 light, Vector3 tint, uint[] colors);
    private delegate bool ValidInputs(Batch? batch, Info? info, Vector3[]? lights);
    private static readonly QueueNine Bulk = (QueueNine)new NineSliceEmitter(typeof(Batch), typeof(Info),
        typeof(NineSliceTests).GetMethod(nameof(FinalLight), BindingFlags.Static | BindingFlags.NonPublic)!).Build().CreateDelegate(typeof(QueueNine));

    private static void FinalLight(Tile tile, ushort type, ref Vector3 light, ref Vector3 tint)
    {
        light *= tint;
        if (tile.Inactive) light *= 0.4f;
        else if (tile.Shine) light *= new Vector3(1.1f, 1.05f, 0.9f);
    }

    // Independently spell out the original switch and per-sprite operations.
    private static void Original(Batch batch, Vector2 position, Info info, Vector3[] lights, Vector3 tileLight, Vector3 tint)
    {
        for (int i = 0; i < 9; i++)
        {
            int x = 0, y = 0, w = 4, h = 4;
            switch (i)
            {
                case 1: x = 4; w = 8; break;
                case 2: x = 12; break;
                case 3: y = 4; h = 8; break;
                case 4: x = 4; y = 4; w = 8; h = 8; break;
                case 5: x = 12; y = 4; h = 8; break;
                case 6: y = 12; break;
                case 7: x = 4; y = 12; w = 8; break;
                case 8: x = 12; y = 12; break;
            }
            var color = new Vector3((lights[i].X + tileLight.X) * 0.5f,
                (lights[i].Y + tileLight.Y) * 0.5f, (lights[i].Z + tileLight.Z) * 0.5f);
            FinalLight(info.tileCache, info.typeCache, ref color, ref tint);
            int r = unchecked((int)(color.X * 255f)), g = unchecked((int)(color.Y * 255f)), b = unchecked((int)(color.Z * 255f));
            if (r > 255) r = 255; if (g > 255) g = 255; if (b > 255) b = 255;
            var packed = new Color { PackedValue = unchecked((uint)(r | (g << 8) | (b << 16) | -16777216)) };
            var sprite = new Sprite
            {
                Source = new Vector4(unchecked(x + info.tileFrameX + info.addFrX), unchecked(y + info.tileFrameY + info.addFrY), w, h),
                Destination = new Vector4(position.X + x, position.Y + y, w * 1f, h * 1f),
                Origin = Vector2.Zero, Rotation = 0, Effects = info.tileSpriteEffect,
                Colors = new Corners { TopLeftColor = packed, TopRightColor = packed, BottomLeftColor = packed, BottomRightColor = packed }
            };
            int index = batch.GetNextSpriteIndex(info.drawTexture);
            batch._spriteDataQueue[index] = sprite;
        }
    }

    [Theory]
    [InlineData(false, 0, 128, 1)]
    [InlineData(false, 3, 4, 9)]
    [InlineData(true, 0, 4, 9)]
    [InlineData(true, 7, 4, 9)]
    [InlineData(true, 30, 4, 9)]
    [InlineData(true, 40, 128, 1)]
    [InlineData(true, 63, 128, 9)]
    [InlineData(true, 64, 128, 1)]
    public void Bulk_MatchesEverySpriteAndAllocatorState(bool layered, int seed, int capacity, int expectedCalls)
    {
        var info = new Info { tileFrameX = 38, tileFrameY = 76, addFrX = 114, addFrY = -38, tileSpriteEffect = 3 };
        var original = new Batch(layered, capacity); var bulk = new Batch(layered, capacity);
        for (int i = 0; i < seed; i++) { original.GetNextSpriteIndex(info.drawTexture); bulk.GetNextSpriteIndex(info.drawTexture); }
        original.Calls = bulk.Calls = 0;
        var lights = Enumerable.Range(0, 9).Select(i => new Vector3(i / 8f, 0.1f + i / 11f, 1.3f - i / 13f)).ToArray();
        Original(original, new Vector2(-17.5f, 125.25f), info, lights, new Vector3(.3f, .5f, .7f), new Vector3(.7f, .8f, .9f));
        Bulk(bulk, new Vector2(-17.5f, 125.25f), info, lights, new Vector3(.3f, .5f, .7f), new Vector3(.7f, .8f, .9f), new uint[9]);
        Equal(original, bulk);
        Assert.Equal(9, original.Calls);
        Assert.Equal(expectedCalls, bulk.Calls);
    }

    [Fact]
    public void Bulk_PreservesRandomColorsFramesEffectsAndInterleavedLayers()
    {
        var random = new Random(7351);
        var original = new Batch(true, 4); var bulk = new Batch(true, 4);
        var textures = new[] { new Texture(), new Texture(), new Texture() };
        var colors = new uint[9];
        for (int trial = 0; trial < 1000; trial++)
        {
            var info = new Info
            {
                drawTexture = textures[trial % 3], typeCache = (ushort)trial,
                tileFrameX = (short)random.Next(short.MinValue, short.MaxValue), tileFrameY = (short)random.Next(short.MinValue, short.MaxValue),
                addFrX = random.Next(-100000, 100000), addFrY = random.Next(-100000, 100000), tileSpriteEffect = trial % 4,
                tileCache = new Tile { Inactive = trial % 7 == 0, Shine = trial % 5 == 0 }
            };
            var lights = Enumerable.Range(0, 9).Select(_ => Vector()).ToArray();
            var position = new Vector2(Vector().X * 1000, Vector().Y * 1000);
            var light = Vector(); var tint = Vector();
            original.SetLayer((uint)(trial % 4)); bulk.SetLayer((uint)(trial % 4));
            Original(original, position, info, lights, light, tint);
            Bulk(bulk, position, info, lights, light, tint, colors);
        }
        Equal(original, bulk);
        Vector3 Vector() => new((float)(random.NextDouble() * 2 - .2), (float)(random.NextDouble() * 2 - .2), (float)(random.NextDouble() * 2 - .2));
    }

    [Fact]
    public void WarmedBulkPath_DoesNotAllocate()
    {
        var batch = new Batch(false, 32); var info = new Info(); var colors = new uint[9]; var lights = new Vector3[9];
        for (int i = 0; i < 100; i++) { batch._queuedSpriteCount = 0; Bulk(batch, Vector2.Zero, info, lights, Vector3.One, Vector3.One, colors); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) { batch._queuedSpriteCount = 0; Bulk(batch, Vector2.Zero, info, lights, Vector3.One, Vector3.One, colors); }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void InputGuard_RejectsIncompleteDrawsBeforeQueueMutation()
    {
        var emitter = new NineSliceEmitter(typeof(Batch), typeof(Info),
            typeof(NineSliceTests).GetMethod(nameof(FinalLight), BindingFlags.Static | BindingFlags.NonPublic)!);
        var valid = (ValidInputs)emitter.BuildInputGuard().CreateDelegate(typeof(ValidInputs));
        var batch = new Batch(false, 32); var info = new Info(); var lights = new Vector3[9];
        Assert.True(valid(batch, info, lights));
        Assert.False(valid(null, info, lights));
        Assert.False(valid(batch, null, lights));
        Assert.False(valid(batch, info, null));
        Assert.False(valid(batch, info, new Vector3[8]));
        info.drawTexture = null!;
        Assert.False(valid(batch, info, lights));
        info.drawTexture = new Texture(); info.tileCache = null!;
        Assert.False(valid(batch, info, lights));
        Assert.Equal(0, batch._queuedSpriteCount);
    }

    private static void Equal(Batch expected, Batch actual)
    {
        Assert.Equal(expected._queuedSpriteCount, actual._queuedSpriteCount);
        Assert.Equal(expected._currentBatchIndex, actual._currentBatchIndex);
        Assert.Equal(expected._spriteTextures, actual._spriteTextures);
        Assert.Equal(expected._batches, actual._batches);
        Assert.Equal(expected._batchData, actual._batchData);
        Assert.Equal(MemoryMarshal.AsBytes(expected._spriteDataQueue.AsSpan()).ToArray(),
            MemoryMarshal.AsBytes(actual._spriteDataQueue.AsSpan()).ToArray());
    }
}
