using System;
using System.Reflection;
using System.Reflection.Emit;

#nullable disable

namespace TerrariaFpsStub
{
    // Generates typed code for the installed game, avoiding reflection, boxing
    // and Terraria/XNA compile-time dependencies in the draw path.
    internal sealed class NineSliceEmitter
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly Type _batch, _info, _sprite, _layer, _slice, _vec2, _vec3, _vec4, _color, _vertex, _texture;
        private readonly FieldInfo _queue, _batches, _slices, _layered, _batchIndex, _count, _textures;
        private readonly MethodInfo _next, _finalLight;

        public NineSliceEmitter(Type batch, Type info, MethodInfo finalLight)
        {
            _batch = batch; _info = info; _finalLight = finalLight;
            _queue = Field(batch, "_spriteDataQueue"); _sprite = _queue.FieldType.GetElementType();
            _batches = Field(batch, "_batches"); _layer = _batches.FieldType.GetElementType();
            _slices = Field(batch, "_batchData"); _slice = _slices.FieldType.GetElementType();
            _layered = Field(batch, "_layeredSortingEnabled", typeof(bool));
            _batchIndex = Field(batch, "_currentBatchIndex", typeof(int));
            _count = Field(batch, "_queuedSpriteCount", typeof(int));
            _textures = Field(batch, "_spriteTextures");
            _texture = Field(info, "drawTexture").FieldType;
            _vec2 = Field(_sprite, "Origin").FieldType;
            _vec4 = Field(_sprite, "Source").FieldType;
            _vertex = Field(_sprite, "Colors").FieldType;
            _color = Field(_vertex, "TopLeftColor").FieldType;
            _vec3 = Field(info, "colorSlices").FieldType.GetElementType();
            _next = batch.GetMethod("GetNextSpriteIndex", Fields, null, new[] { _texture }, null);
            if (_next == null || _next.ReturnType != typeof(int) || _textures.FieldType != _texture.MakeArrayType() ||
                !_sprite.IsValueType || !_layer.IsValueType || !_slice.IsValueType ||
                finalLight == null || !finalLight.IsStatic || finalLight.ReturnType != typeof(void))
                throw new InvalidOperationException("Unsupported nine-slice batch layout.");
            var parameters = finalLight.GetParameters();
            if (parameters.Length != 4 || parameters[0].ParameterType != Field(info, "tileCache").FieldType ||
                parameters[1].ParameterType != typeof(ushort) || parameters[2].ParameterType != _vec3.MakeByRefType() ||
                parameters[3].ParameterType != _vec3.MakeByRefType())
                throw new InvalidOperationException("Unsupported final-light signature.");
            foreach (string name in new[] { "Length", "NextSprite", "Tail" }) Field(_layer, name, typeof(int));
            foreach (string name in new[] { "Start", "Length" }) Field(_slice, name, typeof(int));
            foreach (string name in new[] { "X", "Y", "Z" }) Field(_vec3, name, typeof(float));
            foreach (string name in new[] { "X", "Y", "Z", "W" }) Field(_vec4, name, typeof(float));
        }

        internal Type[] Signature => new[] { _batch, _vec2, _info, _vec3.MakeArrayType(), _vec3, _vec3, typeof(uint[]) };

        internal DynamicMethod BuildInputGuard()
        {
            var method = new DynamicMethod("ValidNineSliceInputs", typeof(bool), new[] { _batch, _info, _vec3.MakeArrayType() }, _batch.Module, true);
            var il = method.GetILGenerator(); var invalid = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brfalse, invalid);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Brfalse, invalid);
            foreach (string name in new[] { "tileCache", "drawTexture" })
            { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, Field(_info, name)); il.Emit(OpCodes.Brfalse, invalid); }
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Brfalse, invalid);
            il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4); Int(il, 9); il.Emit(OpCodes.Blt, invalid);
            Int(il, 1); il.Emit(OpCodes.Ret);
            il.MarkLabel(invalid); Int(il, 0); il.Emit(OpCodes.Ret);
            return method;
        }

        internal DynamicMethod Build(MethodInfo record = null)
        {
            var method = new DynamicMethod("QueueNineTileSlices", typeof(void), Signature, _batch.Module, true);
            var il = method.GetILGenerator();
            var neighbor = il.DeclareLocal(_vec3);
            var adjusted = il.DeclareLocal(_vec3);
            var tint = il.DeclareLocal(_vec3);
            var tile = il.DeclareLocal(Field(_info, "tileCache").FieldType);
            var type = il.DeclareLocal(typeof(ushort));
            var texture = il.DeclareLocal(_texture);
            var baseX = il.DeclareLocal(typeof(int)); var baseY = il.DeclareLocal(typeof(int));
            var first = il.DeclareLocal(typeof(int)); var fast = il.DeclareLocal(typeof(bool));
            var index = il.DeclareLocal(typeof(int)); var sprite = il.DeclareLocal(_sprite.MakeByRefType());
            var packed = il.DeclareLocal(_color);

            LoadInfo(il, "tileCache"); il.Emit(OpCodes.Stloc, tile);
            LoadInfo(il, "typeCache"); il.Emit(OpCodes.Stloc, type);
            LoadInfo(il, "drawTexture"); il.Emit(OpCodes.Stloc, texture);
            il.Emit(OpCodes.Ldarg, 5); il.Emit(OpCodes.Stloc, tint);
            LoadInfo(il, "tileFrameX"); LoadInfo(il, "addFrX"); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, baseX);
            LoadInfo(il, "tileFrameY"); LoadInfo(il, "addFrY"); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, baseY);

            // Complete the original per-slice light adjustment before reserving queue
            // entries. Each color remains independent, with the same operation order.
            for (int i = 0; i < 9; i++)
            {
                il.Emit(OpCodes.Ldarg_3); Int(il, i); il.Emit(OpCodes.Ldelem, _vec3); il.Emit(OpCodes.Stloc, neighbor);
                foreach (string channel in new[] { "X", "Y", "Z" })
                {
                    il.Emit(OpCodes.Ldloca, adjusted);
                    il.Emit(OpCodes.Ldloca, neighbor); il.Emit(OpCodes.Ldfld, Field(_vec3, channel));
                    il.Emit(OpCodes.Ldarga, (short)4); il.Emit(OpCodes.Ldfld, Field(_vec3, channel));
                    il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_R4, 0.5f); il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Stfld, Field(_vec3, channel));
                }
                il.Emit(OpCodes.Ldloc, tile); il.Emit(OpCodes.Ldloc, type);
                il.Emit(OpCodes.Ldloca, adjusted); il.Emit(OpCodes.Ldloca, tint); il.Emit(OpCodes.Call, _finalLight);
                il.Emit(OpCodes.Ldarg, 6); Int(il, i);
                foreach (string channel in new[] { "X", "Y", "Z" })
                { il.Emit(OpCodes.Ldloca, adjusted); il.Emit(OpCodes.Ldfld, Field(_vec3, channel)); }
                il.Emit(OpCodes.Call, typeof(NineSliceGeometry).GetMethod(nameof(NineSliceGeometry.PackColor)));
                il.Emit(OpCodes.Stelem_I4);
            }

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, texture); il.Emit(OpCodes.Call, BuildReservation());
            il.Emit(OpCodes.Stloc, first);
            il.Emit(OpCodes.Ldloc, first); Int(il, 0); il.Emit(OpCodes.Clt); Int(il, 0); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Stloc, fast);
            var decoded = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, fast); il.Emit(OpCodes.Brtrue, decoded);
            il.Emit(OpCodes.Ldloc, first); il.Emit(OpCodes.Not); il.Emit(OpCodes.Stloc, first);
            il.MarkLabel(decoded);

            for (int i = 0; i < 9; i++)
            {
                var selected = il.DefineLabel();
                if (i > 0)
                {
                    var contiguous = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, fast); il.Emit(OpCodes.Brtrue, contiguous);
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, texture); il.Emit(OpCodes.Call, _next);
                    il.Emit(OpCodes.Stloc, index); il.Emit(OpCodes.Br, selected);
                    il.MarkLabel(contiguous);
                }
                il.Emit(OpCodes.Ldloc, first); Int(il, i); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, index);
                il.MarkLabel(selected);
                // Reload after any fallback allocation, which may resize the queue.
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, _queue); il.Emit(OpCodes.Ldloc, index);
                il.Emit(OpCodes.Ldelema, _sprite); il.Emit(OpCodes.Stloc, sprite);
                Source(il, sprite, "X", baseX, NineSliceGeometry.X[i]);
                Source(il, sprite, "Y", baseY, NineSliceGeometry.Y[i]);
                Constant(il, sprite, "Source", "Z", NineSliceGeometry.Width[i]);
                Constant(il, sprite, "Source", "W", NineSliceGeometry.Height[i]);
                Destination(il, sprite, "X", NineSliceGeometry.X[i]);
                Destination(il, sprite, "Y", NineSliceGeometry.Y[i]);
                Constant(il, sprite, "Destination", "Z", NineSliceGeometry.Width[i]);
                Constant(il, sprite, "Destination", "W", NineSliceGeometry.Height[i]);
                il.Emit(OpCodes.Ldloc, sprite); il.Emit(OpCodes.Ldflda, Field(_sprite, "Origin")); il.Emit(OpCodes.Initobj, _vec2);
                il.Emit(OpCodes.Ldloca, packed); il.Emit(OpCodes.Ldarg, 6); Int(il, i); il.Emit(OpCodes.Ldelem_U4);
                il.Emit(OpCodes.Call, _color.GetProperty("PackedValue").GetSetMethod());
                foreach (string corner in new[] { "TopLeftColor", "TopRightColor", "BottomLeftColor", "BottomRightColor" })
                {
                    il.Emit(OpCodes.Ldloc, sprite); il.Emit(OpCodes.Ldflda, Field(_sprite, "Colors"));
                    il.Emit(OpCodes.Ldloc, packed); il.Emit(OpCodes.Stfld, Field(_vertex, corner, _color));
                }
                il.Emit(OpCodes.Ldloc, sprite); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Stfld, Field(_sprite, "Rotation", typeof(float)));
                il.Emit(OpCodes.Ldloc, sprite); LoadInfo(il, "tileSpriteEffect"); il.Emit(OpCodes.Stfld, Field(_sprite, "Effects"));
            }
            if (record != null) { il.Emit(OpCodes.Ldloc, fast); il.Emit(OpCodes.Call, record); }
            il.Emit(OpCodes.Ret);
            return method;
        }

        // Commit one entry with vanilla's allocator, then reserve the remaining eight
        // only if no allocation, layer switch or internal slice boundary is crossed.
        // A negative result encodes the first reserved index (~index) for slow replay.
        internal DynamicMethod BuildReservation()
        {
            var method = new DynamicMethod("ReserveNineTileSprites", typeof(int), new[] { _batch, _texture }, _batch.Module, true);
            var il = method.GetILGenerator();
            var first = il.DeclareLocal(typeof(int)); var layer = il.DeclareLocal(_layer.MakeByRefType());
            var slice = il.DeclareLocal(_slice.MakeByRefType()); var queued = il.DeclareLocal(typeof(int));
            var unlayered = il.DefineLabel(); var fallback = il.DefineLabel(); var success = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, _next); il.Emit(OpCodes.Stloc, first);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, _layered); il.Emit(OpCodes.Brfalse, unlayered);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, _batches);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, _batchIndex); il.Emit(OpCodes.Ldelema, _layer); il.Emit(OpCodes.Stloc, layer);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, _slices);
            il.Emit(OpCodes.Ldloc, layer); il.Emit(OpCodes.Ldfld, Field(_layer, "Tail")); il.Emit(OpCodes.Ldelema, _slice); il.Emit(OpCodes.Stloc, slice);
            il.Emit(OpCodes.Ldloc, slice); il.Emit(OpCodes.Ldfld, Field(_slice, "Start"));
            il.Emit(OpCodes.Ldloc, slice); il.Emit(OpCodes.Ldfld, Field(_slice, "Length")); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, layer); il.Emit(OpCodes.Ldfld, Field(_layer, "NextSprite")); il.Emit(OpCodes.Sub);
            Int(il, 8); il.Emit(OpCodes.Blt, fallback);
            IncrementLayer(il, layer, "Length"); IncrementLayer(il, layer, "NextSprite");
            il.Emit(OpCodes.Br, success);
            il.MarkLabel(unlayered);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, _count); il.Emit(OpCodes.Stloc, queued);
            foreach (var field in new[] { _queue, _textures })
            {
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, field); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Ldloc, queued); il.Emit(OpCodes.Sub); Int(il, 8); il.Emit(OpCodes.Blt, fallback);
            }
            for (int i = 0; i < 8; i++)
            {
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, _textures);
                il.Emit(OpCodes.Ldloc, queued); Int(il, i); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Stelem_Ref);
            }
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, queued); Int(il, 8); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stfld, _count);
            il.MarkLabel(success); il.Emit(OpCodes.Ldloc, first); il.Emit(OpCodes.Ret);
            il.MarkLabel(fallback); il.Emit(OpCodes.Ldloc, first); il.Emit(OpCodes.Not); il.Emit(OpCodes.Ret);
            return method;
        }

        private void IncrementLayer(ILGenerator il, LocalBuilder layer, string name)
        { var f = Field(_layer, name); il.Emit(OpCodes.Ldloc, layer); il.Emit(OpCodes.Dup); il.Emit(OpCodes.Ldfld, f); Int(il, 8); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stfld, f); }
        private void LoadInfo(ILGenerator il, string name) { il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldfld, Field(_info, name)); }
        private void Source(ILGenerator il, LocalBuilder sprite, string axis, LocalBuilder frame, int offset)
        { Address(il, sprite, "Source"); il.Emit(OpCodes.Ldloc, frame); Int(il, offset); il.Emit(OpCodes.Add); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Stfld, Field(_vec4, axis)); }
        private void Destination(ILGenerator il, LocalBuilder sprite, string axis, int offset)
        { Address(il, sprite, "Destination"); il.Emit(OpCodes.Ldarga, (short)1); il.Emit(OpCodes.Ldfld, Field(_vec2, axis)); Int(il, offset); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stfld, Field(_vec4, axis)); }
        private void Constant(ILGenerator il, LocalBuilder sprite, string vector, string axis, int value)
        { Address(il, sprite, vector); il.Emit(OpCodes.Ldc_R4, (float)value); il.Emit(OpCodes.Stfld, Field(_vec4, axis)); }
        private void Address(ILGenerator il, LocalBuilder sprite, string name)
        { il.Emit(OpCodes.Ldloc, sprite); il.Emit(OpCodes.Ldflda, Field(_sprite, name)); }
        private static void Int(ILGenerator il, int value) => il.Emit(OpCodes.Ldc_I4, value);
        private static FieldInfo Field(Type type, string name, Type expected = null)
        {
            var field = type.GetField(name, Fields);
            if (field == null || (expected != null && field.FieldType != expected))
                throw new MissingFieldException(type.FullName, name);
            return field;
        }
    }
}
