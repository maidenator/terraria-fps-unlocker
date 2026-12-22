using System;
using System.Reflection;
using System.Reflection.Emit;

#nullable disable

namespace TerrariaFpsStub
{
    // One instance per thread. Items stay distinct throughout a draw, including
    // nested draws, and are only reused after the outer draw's batches finish.
    internal sealed class TileDrawScratchPool
    {
        private readonly object[] _items;
        private readonly Func<object> _create;
        private readonly Action<object> _reset;
        private int _depth, _next;
        private bool _hasItems;
        public bool ResetFailed { get; private set; }
        public long Created { get; private set; }
        public long Reused { get; private set; }
        public long Fallback { get; private set; }

        public TileDrawScratchPool(Func<object> create, Action<object> reset, int capacity = 8192)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _create = create ?? throw new ArgumentNullException(nameof(create));
            _reset = reset ?? throw new ArgumentNullException(nameof(reset));
            _items = new object[capacity];
        }

        public void Begin() { if (_depth++ == 0) _next = 0; }
        public void End() { if (_depth > 0 && --_depth == 0) _next = 0; }

        public object Rent()
        {
            if (ResetFailed || _depth == 0 || _next >= _items.Length)
            {
                Fallback++;
                return _create();
            }
            int index = _next++;
            object item = _items[index];
            if (item == null)
            {
                item = _items[index] = _create();
                _hasItems = true;
                Created++;
            }
            else
            {
                try { _reset(item); }
                catch
                {
                    // A failed optimization must fall back to vanilla construction.
                    ResetFailed = true;
                    Fallback++;
                    return _create();
                }
                Reused++;
            }
            return item;
        }

        public void Clear()
        {
            if (_depth != 0 || !_hasItems) return;
            Array.Clear(_items, 0, _items.Length);
            _hasItems = false;
        }

        // The caller validates the vanilla constructor: all scalar/reference fields
        // start at zero/null and its only initialization is a nine-element array.
        internal static void BuildAccessors(Type type, FieldInfo arrayField,
            out Func<object> create, out Action<object> reset)
        {
            if (type.BaseType != typeof(object) || arrayField.DeclaringType != type ||
                !arrayField.FieldType.IsArray || arrayField.IsInitOnly)
                throw new ArgumentException("Unsupported tile scratch layout.");
            var constructor = type.GetConstructor(Type.EmptyTypes);
            if (constructor == null) throw new ArgumentException("Tile scratch constructor missing.");
            var factory = new DynamicMethod("CreateTileDrawScratch", typeof(object), Type.EmptyTypes, type.Module, true);
            var il = factory.GetILGenerator();
            il.Emit(OpCodes.Newobj, constructor);
            il.Emit(OpCodes.Ret);
            create = (Func<object>)factory.CreateDelegate(typeof(Func<object>));

            var cleaner = new DynamicMethod("ResetTileDrawScratch", typeof(void), new[] { typeof(object) }, type.Module, true);
            il = cleaner.GetILGenerator();
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field == arrayField) continue;
                if (field.IsInitOnly) throw new ArgumentException("Readonly tile scratch field.");
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, type);
                il.Emit(OpCodes.Ldflda, field);
                il.Emit(OpCodes.Initobj, field.FieldType);
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, type);
            il.Emit(OpCodes.Ldfld, arrayField);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldc_I4, 9);
            il.Emit(OpCodes.Call, typeof(Array).GetMethod(nameof(Array.Clear), new[] { typeof(Array), typeof(int), typeof(int) }));
            il.Emit(OpCodes.Ret);
            reset = (Action<object>)cleaner.CreateDelegate(typeof(Action<object>));
        }
    }
}
