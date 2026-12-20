namespace AngleSharp.Js
{
    using AngleSharp.Scripting;
    using Jint;
    using Jint.Native;
    using Jint.Native.Function;
    using Jint.Native.Object;
    using Jint.Native.Symbol;
    using AngleSharp.Js.Cache;
    using System;
    using System.Reflection;

    /// <summary>
    /// Picks one of several overloads of a DOM operation (e.g. scrollTo(x, y) and
    /// scrollTo(options)) for the arguments of a call, in the spirit of WebIDL's overload
    /// resolution: the number of arguments decides first, their types second.
    /// </summary>
    static class OverloadResolution
    {
        public static T SelectOverload<T>(this T[] overloads, JsValue[] arguments)
            where T : MethodBase
        {
            var count = arguments.Length;

            //  Trailing undefined arguments count as not passed.
            while (count > 0 && arguments[count - 1].IsUndefined())
            {
                count--;
            }

            var best = overloads[0];
            var bestScore = Int32.MinValue;

            foreach (var overload in overloads)
            {
                var score = Score(overload, arguments, count);

                if (score > bestScore)
                {
                    best = overload;
                    bestScore = score;
                }
            }

            return best;
        }

        /// <summary>
        /// Picks one of several registered overloads, by the same rules as for reflected ones.
        /// </summary>
        public static Int32 SelectSignature(this DomSignature[] signatures, JsValue[] arguments)
        {
            var count = CountPassed(arguments);
            var best = 0;
            var bestScore = Int32.MinValue;

            for (var i = 0; i < signatures.Length; i++)
            {
                var signature = signatures[i];
                var parameters = signature.Parameters;
                var score = count < signature.Required
                    ? -1000 + count - signature.Required
                    : count > parameters.Count && !signature.IsVariadic ? parameters.Count - count : 0;

                if (count >= signature.Required)
                {
                    for (var j = 0; j < Math.Min(count, parameters.Count); j++)
                    {
                        var type = parameters[j];
                        var isRest = signature.IsVariadic && j == parameters.Count - 1;
                        score += Match(arguments[j], isRest ? type.GetElementType() : type);
                    }
                }

                if (score > bestScore)
                {
                    best = i;
                    bestScore = score;
                }
            }

            return best;
        }

        private static Int32 CountPassed(JsValue[] arguments)
        {
            var count = arguments.Length;

            while (count > 0 && arguments[count - 1].IsUndefined())
            {
                count--;
            }

            return count;
        }

        private static Int32 Score(MethodBase method, JsValue[] arguments, Int32 count)
        {
            var description = MethodDescription.Of(method);
            var parameters = description.Parameters;
            var offset = description.HasReceiver ? 1 : 0;
            var available = parameters.Length - offset;
            var required = 0;

            var last = description.TakesParamArray ? parameters.Length - 1 : parameters.Length;

            for (var i = offset; i < last; i++)
            {
                if (!parameters[i].IsOptional)
                {
                    required++;
                }
            }

            if (count < required)
            {
                return -1000 + count - required;
            }

            var score = count > available ? available - count : 0;

            for (var i = 0; i < Math.Min(count, available); i++)
            {
                score += Match(arguments[i], parameters[i + offset].ParameterType);
            }

            return score;
        }

        private static Int32 Match(JsValue value, Type type)
        {
            var target = Nullable.GetUnderlyingType(type) ?? type;
            var info = target.GetTypeInfo();

            //  WebIDL any takes everything; an object better than Object does, which gets the bytes
            //  of a buffer source, and a primitive worse than a parameter of its own type
            if (target == typeof(JsValue))
            {
                return value is ObjectInstance ? 2 : 1;
            }

            if (value.IsNumber())
            {
                return IsNumeric(target) ? 2 : target == typeof(Object) ? 1 : 0;
            }

            if (value.IsBoolean())
            {
                return target == typeof(Boolean) ? 2 : target == typeof(Object) ? 1 : 0;
            }

            if (value.IsString())
            {
                return target == typeof(String) ? 2 : info.IsEnum || target == typeof(Object) ? 1 : 0;
            }

            if (value.IsNull() || value.IsUndefined())
            {
                return !info.IsValueType || type != target ? 1 : 0;
            }

            if (value.IsBigInt())
            {
                return target == typeof(System.Numerics.BigInteger) ? 2 : target == typeof(Object) ? 1 : 0;
            }

            if (value.IsCallable())
            {
                return info.IsSubclassOf(typeof(Delegate)) ? 2 : target == typeof(Object) ? 1 : 0;
            }

            if (value is IDomProxy proxy)
            {
                return info.IsAssignableFrom(proxy.Value.GetType().GetTypeInfo()) ? 3 : 0;
            }

            if (value.IsBufferSource())
            {
                return target == typeof(Byte[]) || target == typeof(ArraySegment<Byte>) ? 3 : target == typeof(Object) ? 1 : 0;
            }

            if (value.IsArray())
            {
                //  Bytes also take an array of numbers, but that is rarely what such an overload is for.
                return target == typeof(Byte[]) ? 2 : target.GetSequenceElementType() != null ? 3 : info.IsClass && target != typeof(String) ? 1 : 0;
            }

            if (target.GetSequenceElementType() != null)
            {
                //  Other iterables also make a sequence, e.g. a Set.
                return value is ObjectInstance iterable && iterable.Get(GlobalSymbolRegistry.Iterator).IsCallable() ? 3 : 0;
            }

            //  A plain object fits a dictionary (e.g. ScrollToOptions), not a primitive or sequence.
            return info.IsClass && target != typeof(String) && !target.IsArray ? 2 : 0;
        }

        private static Boolean IsNumeric(Type type) =>
            type == typeof(Double) || type == typeof(Single) || type == typeof(Int32) || type == typeof(Int64) ||
            type == typeof(UInt32) || type == typeof(UInt16) || type == typeof(Int16) || type == typeof(Byte) ||
            type == typeof(UInt64) || type == typeof(SByte) || type == typeof(Decimal);
    }
}
