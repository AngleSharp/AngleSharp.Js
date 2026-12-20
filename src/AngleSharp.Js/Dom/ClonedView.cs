namespace AngleSharp.Js.Dom
{
    using Jint;
    using Jint.Native;
    using Jint.Native.Object;
    using Jint.Native.Symbol;
    using Jint.Native.TypedArray;
    using Jint.Runtime;
    using System;

    /// <summary>
    /// The structured clone of a view on a buffer (a typed array or a DataView): its kind, a
    /// copy of its whole buffer and the part of it the view sees, which gives the same kind of
    /// view on a new buffer in the engine receiving it.
    /// </summary>
    sealed class ClonedView
    {
        private const String DataView = "DataView";

        private readonly String _kind;
        private readonly Byte[] _buffer;
        private readonly Int32 _byteOffset;
        private readonly Int32 _length;

        private ClonedView(String kind, Byte[] buffer, Int32 byteOffset, Int32 length)
        {
            _kind = kind;
            _buffer = buffer;
            _byteOffset = byteOffset;
            _length = length;
        }

        /// <summary>
        /// Gets the clone of a view, i.e. of a buffer source that is no ArrayBuffer.
        /// </summary>
        public static ClonedView Of(ObjectInstance view)
        {
            //  the getter of %TypedArray%.prototype tells the kind from the internal slot, so a
            //  subclass is cloned as the kind it extends; anything else here is a DataView
            var tag = view is JsTypedArray ? view.Get(GlobalSymbolRegistry.ToStringTag) : JsValue.Undefined;
            var kind = tag.IsString() ? tag.AsString() : DataView;
            var buffer = (Byte[])((Byte[])view.Get("buffer").ToObject()).Clone();
            var byteOffset = (Int32)TypeConverter.ToNumber(view.Get("byteOffset"));
            var length = view is JsTypedArray typed ? (Int32)typed.Length : (Int32)TypeConverter.ToNumber(view.Get("byteLength"));
            return new ClonedView(kind, buffer, byteOffset, length);
        }

        /// <summary>
        /// Gets a new view of this kind for scripts of the given engine.
        /// </summary>
        public JsValue ToJsValue(EngineInstance engine)
        {
            var intrinsics = engine.Jint.Intrinsics;
            //  a copy, as the clone may be read again (e.g. history.state) and the script owns its buffer
            var buffer = intrinsics.ArrayBuffer.Construct((Byte[])_buffer.Clone());

            if (_kind == DataView)
            {
                return engine.Jint.Construct(engine.DataViewConstructor, buffer, _byteOffset, _length);
            }

            TypedArrayConstructor constructor = _kind switch
            {
                "Int8Array" => intrinsics.Int8Array,
                "Uint8Array" => intrinsics.Uint8Array,
                "Uint8ClampedArray" => intrinsics.Uint8ClampedArray,
                "Int16Array" => intrinsics.Int16Array,
                "Uint16Array" => intrinsics.Uint16Array,
                "Int32Array" => intrinsics.Int32Array,
                "Uint32Array" => intrinsics.Uint32Array,
                "Float16Array" => intrinsics.Float16Array,
                "Float32Array" => intrinsics.Float32Array,
                "Float64Array" => intrinsics.Float64Array,
                "BigInt64Array" => intrinsics.BigInt64Array,
                "BigUint64Array" => intrinsics.BigUint64Array,
                _ => intrinsics.Uint8Array,
            };
            return constructor.Construct(buffer, _byteOffset, _length);
        }
    }
}
