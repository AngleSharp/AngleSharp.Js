namespace AngleSharp.Js.Dom
{
    using AngleSharp.Dom;
    using Jint;
    using Jint.Native;
    using Jint.Native.Array;
    using Jint.Native.Function;
    using Jint.Native.Object;
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    /// <summary>
    /// A copy of a value for another realm (HTML 2.7), which holds nothing of the one it comes
    /// from: a script object of one engine can't be used by another one, and handing it over would
    /// hand over that engine, too. Functions and DOM objects can't be cloned.
    /// </summary>
    /// <remarks>
    /// A copy for script (e.g. a message) keeps BigInts and the kind of a view on a buffer (e.g. a
    /// Uint8Array); one for a host (<see cref="ScriptValueCloner"/>) has the forms its contract
    /// names, i.e. the bytes the view sees.
    /// </remarks>
    static class StructuredClone
    {
        private const Int32 MaxDepth = 256;

        public static Object Clone(Object value) => Clone(value, new HashSet<Object>(), null, 0, true);

        public static Object Clone(Object value, IDictionary<MessagePort, MessagePort> ports) =>
            Clone(value, new HashSet<Object>(), ports, 0, true);

        /// <summary>
        /// Gets the copy for a host, see <see cref="IScriptValueCloner.Clone"/>.
        /// </summary>
        public static Object CloneForHost(Object value) => Clone(value, new HashSet<Object>(), null, 0, false);

        private static Object Clone(Object value, HashSet<Object> path, IDictionary<MessagePort, MessagePort> ports, Int32 depth, Boolean forScript)
        {
            switch (value)
            {
                case null:
                case String:
                case Boolean:
                case Double:
                case Int32:
                case DateTime:
                case Byte[]:
                    return value;
                case BigInteger when forScript:
                    return value;
                case MessagePort port when ports != null && ports.TryGetValue(port, out var transferredPort):
                    return transferredPort;
                case MessagePort:
                    throw new DomException(DomError.DataClone);
                case JsValue js when js is not ObjectInstance:
                    return js.IsUndefined() ? JsValue.Undefined : js.IsNull() ? null : Clone(js.ToObject(), path, ports, depth, forScript);
                case ObjectInstance source when source is not IDomProxy && source is not Function && depth < MaxDepth && path.Add(source):
                    var result = CloneObject(source, path, ports, depth, forScript);
                    path.Remove(source);
                    return result;
                case ObjectInstance source when source is IDomProxy proxy && proxy.Value is MessagePort port:
                    return ports != null && ports.TryGetValue(port, out var transferredProxy) ? transferredProxy : throw new DomException(DomError.DataClone);
                default:
                    throw new DomException(DomError.DataClone);
            }
        }

        private static Object CloneObject(ObjectInstance source, HashSet<Object> path, IDictionary<MessagePort, MessagePort> ports, Int32 depth, Boolean forScript)
        {
            if (source is JsDate date)
            {
                return date.ToObject();
            }

            if (source.IsBufferSource())
            {
                return forScript && source is not JsArrayBuffer ? ClonedView.Of(source) : source.GetBytes();
            }

            if (source is ArrayInstance array)
            {
                var items = new Object[(Int32)array.Get("length").AsNumber()];

                for (var i = 0; i < items.Length; i++)
                {
                    items[i] = Clone(array.Get(i), path, ports, depth + 1, forScript);
                }

                return items;
            }

            var record = new Dictionary<String, Object>();

            foreach (var key in source.GetOwnPropertyKeys())
            {
                if (key.IsString() && source.GetOwnProperty(key).Enumerable)
                {
                    record[key.AsString()] = Clone(source.Get(key), path, ports, depth + 1, forScript);
                }
            }

            return record;
        }
    }
}
