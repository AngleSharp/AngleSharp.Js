namespace AngleSharp.Js
{
    using AngleSharp.Attributes;
    using AngleSharp.Dom;
    using AngleSharp.Html.Dom;
    using AngleSharp.Js.Cache;
    using Jint;
    using Jint.Native;
    using Jint.Native.Number;
    using Jint.Native.Object;
    using Jint.Native.Symbol;
    using Jint.Runtime;
    using Jint.Runtime.Descriptors;
    using Jint.Runtime.Interop;
    using System;
    using System.Diagnostics.CodeAnalysis;
    using System.Collections;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading.Tasks;

    static class EngineExtensions
    {
        public static JsValue ToJsValue(this Object obj, EngineInstance engine)
        {
            if (obj != null)
            {
                if (obj is JsValue value)
                {
                    return value;
                }
                else if (obj is JavaScriptException thrown)
                {
                    //  what script threw, e.g. for the error of an ErrorEvent
                    return thrown.Error;
                }
                else if (obj is DomException exception)
                {
                    return engine.GetDomException(exception);
                }
                else if (engine.IsOutOfReach(obj))
                {
                    return JsValue.Null;
                }
                else if (obj is String)
                {
                    return JsValue.FromObjectWithType(engine.Jint, obj, typeof(String));
                }
                else if (obj is Int32)
                {
                    return JsValue.FromObjectWithType(engine.Jint, obj, typeof(Int32));
                }
                else if (obj is UInt32)
                {
                    return JsValue.FromObjectWithType(engine.Jint, obj, typeof(UInt32));
                }
                else if (obj is Double)
                {
                    return JsValue.FromObjectWithType(engine.Jint, obj, typeof(Double));
                }
                else if (obj is Single)
                {
                    return JsValue.FromObjectWithType(engine.Jint, obj, typeof(Single));
                }
                else if (obj is Boolean)
                {
                    return JsValue.FromObjectWithType(engine.Jint, obj, typeof(Boolean));
                }
                else if (obj is Enum literal)
                {
                    //  a registration is all there is, see DomRegistration
                    var name = engine.Surface != null ? engine.Surface.GetLiteral(literal) : DomReflection.IsSupported ? literal.GetLiteralName() : throw DomReflection.NotSupported();

                    if (name != null)
                    {
                        return JsValue.FromObjectWithType(engine.Jint, name, typeof(String));
                    }

                    return JsValue.FromObjectWithType(engine.Jint, obj, typeof(Enum));
                }
                else if (obj is Int64 || obj is UInt64 || obj is Int16 || obj is UInt16 || obj is Byte || obj is SByte || obj is Decimal)
                {
                    return JsNumber.Create(Convert.ToDouble(obj, System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (obj is DateTime date)
                {
                    return JsValue.FromObject(engine.Jint, date);
                }
                else if (obj is Byte[] bytes)
                {
                    //  What WebIDL calls an ArrayBuffer; a copy as the object owning the array keeps it.
                    return engine.Jint.Intrinsics.ArrayBuffer.Construct((Byte[])bytes.Clone());
                }
                else if (obj is Dom.ClonedView clonedView)
                {
                    //  e.g. a Uint8Array of a message, which arrives as one
                    return clonedView.ToJsValue(engine);
                }
                else if (obj is ArraySegment<Byte> segment)
                {
                    //  What WebIDL calls a Uint8Array, i.e. a view rather than the buffer itself.
                    var view = new Byte[segment.Count];

                    if (segment.Count > 0)
                    {
                        Buffer.BlockCopy(segment.Array, segment.Offset, view, 0, segment.Count);
                    }

                    return engine.Jint.Intrinsics.Uint8Array.Construct(engine.Jint.Intrinsics.ArrayBuffer.Construct(view), null, null);
                }
                else if (obj is Task task)
                {
                    return engine.CreatePromise(task);
                }
                else if (obj is Delegate callback)
                {
                    //  e.g. an exported function of a WebAssembly module, which scripts call
                    return engine.GetFunction(callback);
                }
                else if (obj is System.Numerics.BigInteger integer)
                {
                    return new JsBigInt(integer);
                }
                else if (obj is Memory<Byte> memory)
                {
                    return engine.GetSharedBuffer(memory);
                }
                else if (obj is IDictionary<String, Object> record)
                {
                    //  A WebIDL record (e.g., the object of a JSON response) arrives as a plain object
                    var result = new JsObject(engine.Jint);

                    foreach (var entry in record)
                    {
                        result.FastSetDataProperty(entry.Key, entry.Value.ToJsValue(engine));
                    }

                    return result;
                }
                else if (obj is Array array)
                {
                    //  A WebIDL sequence (e.g., the records given to a MutationObserver callback)
                    //  arrives as a new JS array, so for...of, spread and the array methods work
                    var items = new JsValue[array.Length];

                    for (var i = 0; i < items.Length; i++)
                    {
                        items[i] = array.GetValue(i).ToJsValue(engine);
                    }

                    return new JsArray(engine.Jint, items);
                }

                return engine.GetDomNode(obj);
            }

            return JsValue.Null;
        }

        public static JsValue ToJsValue(this Object obj, EngineInstance engine, Type type)
        {
            if (obj != null && type != null && type.IsDomType())
            {
                return engine.IsOutOfReach(obj) ? JsValue.Null : engine.GetDomNode(obj, type);
            }

            return obj.ToJsValue(engine);
        }

        /// <summary>
        /// Converts what a DOM member returned, which a mutable list of the DOM (a WebIDL
        /// ObservableArray) is an array for.
        /// </summary>
        public static JsValue ToJsValue(this Object obj, EngineInstance engine, MethodDescription description) =>
            description.ObservableElementType is Type elementType && obj is IEnumerable && !engine.IsOutOfReach(obj)
                ? engine.GetObservableArray(obj, elementType)
                : obj.ToJsValue(engine, description.ReturnType);

        public static ClrFunction AsValue(this Engine engine, string name, Func<JsValue, JsValue[], JsValue> func) =>
            new ClrFunction(engine, name, func);

        public static PropertyDescriptor AsProperty(this Engine engine, JsValue getter = null, JsValue setter = null) =>
            new GetSetPropertyDescriptor(getter, setter, true, getter != null && setter != null);

        public static Object[] BuildArgs(this EngineInstance context, MethodBase method, JsValue[] arguments)
        {
            //  only a member found by reflection is invoked as a method; a registered one is a delegate
            if (!DomReflection.IsSupported)
            {
                throw DomReflection.NotSupported();
            }

            var description = MethodDescription.Of(method);
            var parameters = description.Parameters;
            var initDict = description.InitDict;
            var max = parameters.Length;
            var args = new Object[max];
            var offset = 0;

            if (description.TakesWindow)
            {
                if (arguments.Length == 0 || arguments[0].FromJsValue() is IWindow == false)
                {
                    args[offset++] = context.Window.Value;
                }
            }

            if (description.TakesParamArray)
            {
                max--;
            }

            if (initDict != null && arguments.Length + offset > initDict.Offset)
            {
                arguments = ExpandInitDict(arguments, parameters, initDict, max, offset);
            }

            var n = Math.Min(arguments.Length, max - offset);

            for (var i = 0; i < n; i++)
            {
                var parameter = parameters[i + offset];

                if (parameter.IsOptional && arguments[i].IsUndefined())
                {
                    args[i + offset] = parameter.DefaultValue;
                }
                else
                {
                    args[i + offset] = arguments[i].As(parameter.ParameterType, context);
                }
            }

            for (var i = n + offset; i < max; i++)
            {
                if (parameters[i].IsOptional)
                {
                    args[i] = parameters[i].DefaultValue;
                }
                else
                {
                    args[i] = parameters[i].ParameterType.GetDefaultValue();
                }
            }

            if (max != parameters.Length)
            {
                var array = Array.CreateInstance(parameters[max].ParameterType.GetElementType(), Math.Max(0, arguments.Length - max));

                for (var i = max; i < arguments.Length; i++)
                {
                    //  A WebIDL (Node or DOMString)... such as of append takes text as a text node.
                    var item = arguments[i].FromJsValue();

                    if (item is not null and not INode && array.GetType().GetElementType() == typeof(INode))
                    {
                        item = ((IWindow)context.Window.Value).Document.CreateTextNode(TypeConverter.ToString(arguments[i]));
                    }

                    array.SetValue(item, i - max);
                }

                args[max] = array;
            }

            return args;
        }

        private static JsValue[] ExpandInitDict(JsValue[] arguments, ParameterDescription[] parameters, DomInitDictAttribute initDict, Int32 max, Int32 offset)
        {
            var newArgs = new JsValue[max - offset];
            var end = initDict.Offset - offset;
            var obj = arguments[end].AsObject();

            for (var i = 0; i < end; i++)
            {
                newArgs[i] = arguments[i];
            }

            for (var i = end + offset; i < max; i++)
            {
                var p = parameters[i];
                var name = p.Name;

                if (obj.HasProperty(name))
                {
                    newArgs[i - offset] = obj.Get(name);
                }
                else
                {
                    //  what has no default isn't to become the text "undefined" or the like
                    newArgs[i - offset] = p.IsOptional ? JsValue.Undefined : JsValue.Null;
                }
            }

            arguments = newArgs;
            return arguments;
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        public static void AddConstructors(this EngineInstance engine, ObjectInstance ctx, Assembly assembly)
        {
            foreach (var exportedType in assembly.ExportedTypes)
            {
                var enumDefinition = exportedType.GetEnumLiteralDefinition();

                if (enumDefinition != null)
                {
                    SetEnumLiteral(engine, ctx, enumDefinition);
                }
            }

            //  A mixin has no name of its own for scripts, and what a namespace holds is found there.
            var namespaces = engine.Namespaces;
            var exposed = assembly.ExportedTypes.Where(m => !m.HasNoInterfaceObject() && m.GetDomNamespace(namespaces) == null);
            var definitions = SelectConstructors(exposed);

            foreach (var definition in definitions)
            {
                var property = definition.Value.Type.IsDomNamespace()
                    ? CreateNamespaceProperty(engine, definition.Value)
                    : CreateConstructorProperty(engine, definition.Value);
                ctx.FastSetProperty(definition.Key, property);
            }
        }

        //  A namespace is writable and configurable, but not enumerable, like an interface object.
        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        private static PropertyDescriptor CreateNamespaceProperty(EngineInstance engine, ConstructorDefinition definition) =>
            PropertyDescriptor.CreateLazy(
                new ConstructorRequest(engine, definition),
                static request => request.Instance.CreateNamespace(request.Definition),
                PropertyFlag.NonEnumerable);

        /// <summary>
        /// Creates the object of a WebIDL namespace: its static members, its constants and the
        /// interfaces exposed to it (e.g. WebAssembly.Module), but no constructor of its own.
        /// </summary>
        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        internal static ObjectInstance CreateNamespace(this EngineInstance engine, ConstructorDefinition definition)
        {
            var obj = new JsObject(engine.Jint);
            DomConstructorInstance.AddStaticMembers(engine, obj, definition.Type.GetStaticMembers());

            foreach (var constant in engine.Libs.GetConstants(definition.Name))
            {
                obj.FastSetProperty(constant.Key, new PropertyDescriptor(JsNumber.Create(constant.Value), false, true, false));
            }

            var members = engine.Libs
                .SelectMany(m => m.ExportedTypes)
                .Where(m => !m.IsDomNamespace() && definition.Names.Contains(m.GetDomNamespace(engine.Namespaces)));

            foreach (var member in SelectConstructors(members))
            {
                obj.FastSetProperty(member.Key, CreateConstructorProperty(engine, member.Value));
            }

            obj.FastSetProperty(GlobalSymbolRegistry.ToStringTag, new PropertyDescriptor(definition.Name, false, false, true));
            return obj;
        }

        internal static void SetEnumLiteral(EngineInstance engine, ObjectInstance obj, EnumLiteralDefinition enumDefinition)
        {
            var target = obj.Get(enumDefinition.Name) as ObjectInstance;

            if (target == null)
            {
                target = engine.Jint.Intrinsics.Object.Construct(Array.Empty<JsValue>(), JsValue.Undefined);
                obj.FastSetProperty(enumDefinition.Name, new PropertyDescriptor(target, false, true, false));
            }

            foreach (var member in enumDefinition.Members)
            {
                var constant = JsNumber.Create(Convert.ToDouble(member.Value));

                target.FastSetProperty(member.Name, new PropertyDescriptor(
                    constant,
                    false,
                    true,
                    false));
            }
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        internal static IReadOnlyDictionary<String, ConstructorDefinition> SelectConstructors(IEnumerable<Type> exportedTypes)
        {
            var selected = new Dictionary<String, ConstructorCandidate>(StringComparer.Ordinal);

            foreach (var exportedType in exportedTypes)
            {
                var definition = exportedType.GetConstructorDefinition();

                if (definition == null)
                {
                    continue;
                }

                var rank = GetExposureRank(exportedType);

                foreach (var name in definition.Names)
                {
                    if (!selected.TryGetValue(name, out var existing) || rank > existing.Rank)
                    {
                        selected[name] = new ConstructorCandidate(definition, rank);
                    }
                }
            }

            var result = new Dictionary<String, ConstructorDefinition>(selected.Count, StringComparer.Ordinal);

            foreach (var selectedName in selected)
            {
                result[selectedName.Key] = selectedName.Value.Definition;
            }

            return result;
        }

        private static Int32 GetExposureRank(Type type)
        {
            var typeInfo = type.GetTypeInfo();

            if (typeInfo.IsClass)
            {
                return 2;
            }

            if (typeInfo.IsInterface)
            {
                return 1;
            }

            return 0;
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        public static void AddConstructorFunctions(this EngineInstance engine, ObjectInstance ctx, Assembly assembly)
        {
            foreach (var exportedType in assembly.ExportedTypes)
            {
                engine.AddConstructorFunction(ctx, exportedType);
            }
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        public static void AddInstances(this EngineInstance engine, ObjectInstance obj, Assembly assembly)
        {
            foreach (var exportedType in assembly.ExportedTypes)
            {
                engine.AddInstance(obj, exportedType);
            }
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        public static void AddConstructor(this EngineInstance engine, ObjectInstance obj, Type type)
        {
            var enumDefinition = type.GetEnumLiteralDefinition();

            if (enumDefinition != null)
            {
                SetEnumLiteral(engine, obj, enumDefinition);

                return;
            }

            var definition = type.GetConstructorDefinition();

            if (definition != null)
            {
                foreach (var name in definition.Names)
                {
                    obj.FastSetProperty(name, CreateConstructorProperty(engine, definition));
                }
            }
        }

        /// <summary>
        /// The property an exposed type is published under, on the window and on the global object.
        /// A document names a handful of the types an assembly exposes, but a property is registered
        /// for every one of them, so the constructor object behind it is only built once script reads
        /// the property.
        /// </summary>
        /// <remarks>
        /// The attributes are the ones an eagerly written constructor had: enumerable, but neither
        /// writable nor configurable. A lazy descriptor rather than a hand-written custom-valued one
        /// because it stops being lazy once it holds its value, and the engine's global-identifier
        /// cache declines a descriptor that could still compute - permanently, since it has no way to
        /// learn that a custom value became a constant. A type name is exactly the sort of global a
        /// script reads over and over.
        /// </remarks>
        internal static PropertyDescriptor CreateConstructorProperty(EngineInstance engine, ConstructorDefinition definition) =>
            PropertyDescriptor.CreateLazy(
                new ConstructorRequest(engine, definition),
                static request => request.Instance.GetDomConstructor(request.Definition),
                PropertyFlag.NonEnumerable);

        //  Handed to the factory instead of captured by it, so that the delegate above is the same
        //  one for every type rather than a closure allocated per registered name.
        private readonly struct ConstructorRequest
        {
            public ConstructorRequest(EngineInstance instance, ConstructorDefinition definition)
            {
                Instance = instance;
                Definition = definition;
            }

            public EngineInstance Instance { get; }

            public ConstructorDefinition Definition { get; }
        }

        private readonly struct ConstructorCandidate
        {
            public ConstructorCandidate(ConstructorDefinition definition, Int32 rank)
            {
                Definition = definition;
                Rank = rank;
            }

            public ConstructorDefinition Definition { get; }

            public Int32 Rank { get; }
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        public static void AddConstructorFunction(this EngineInstance engine, ObjectInstance obj, Type type)
        {
            var apply = type.GetConstructorFunctionAction();
            apply.Invoke(engine, obj);
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        public static void AddInstance(this EngineInstance engine, ObjectInstance obj, Type type)
        {
            var apply = type.GetInstanceAction();
            apply.Invoke(engine, obj);
        }

        /// <summary>
        /// Gets the engine a value belongs to, or null when nothing about it says.
        /// </summary>
        /// <remarks>
        /// A member declared on a shared prototype layout runs on behalf of whichever engine
        /// instantiated it, so it has to work that out from the receiver. A DOM object answers
        /// directly; anything else - the global object, or a plain object given a DOM prototype
        /// by Object.create - answers through the first prototype in its chain that is one of
        /// ours. Only a call made with no receiver at all leaves the question unanswerable.
        /// </remarks>
        public static EngineInstance GetEngineInstance(this JsValue value)
        {
            if (value is IDomProxy proxy)
            {
                return proxy.Instance;
            }

            for (var obj = value as ObjectInstance; obj != null; obj = obj.Prototype)
            {
                var state = DomPrototypeState.Of(obj);

                if (state != null)
                {
                    return state.Instance;
                }
            }

            return null;
        }

        /// <summary>
        /// Invokes a DOM member on behalf of the engine the receiver belongs to.
        /// </summary>
        public static JsValue CallShared(MethodInfo method, JsValue thisObject, JsValue[] arguments)
        {
            var instance = thisObject.GetEngineInstance();

            if (instance == null)
            {
                //  A DOM member torn off its object and called with no receiver - what a browser
                //  answers with a TypeError, and what the engine-bound member this replaces used
                //  to answer by invoking against the window and failing further in.
                throw new JavaScriptException("Illegal invocation.");
            }

            return instance.Call(method, thisObject, arguments);
        }

        public static JsValue CallSameObject(MethodInfo method, JsValue thisObject)
        {
            var instance = thisObject.GetEngineInstance();

            if (instance == null)
            {
                throw new JavaScriptException("Illegal invocation.");
            }

            var target = thisObject is IDomProxy node ? node.Value : instance.Window.Value;
            return instance.GetSameObject(target, method);
        }

        /// <summary>
        /// Gets the method to invoke on the given target. An interface may name a member it
        /// re-declares explicitly - IHtmlCollection gives IReadOnlyList's indexer the name "item"
        /// - and that slot has no implementation to invoke; the member of the interface it stands
        /// for has. Likewise, objects sharing a prototype need not implement the same interfaces,
        /// and invoking the member of an interface the target lacks fails. Either way the public
        /// interface method of the same name and signature is taken from the target instead.
        /// </summary>
        private static MethodInfo BindToTarget(MethodInfo method, Object target)
        {
            var declaringType = method.DeclaringType;

            if (target == null || declaringType == null || !declaringType.GetTypeInfo().IsInterface ||
                (method.IsPublic && declaringType.IsInstanceOfType(target)))
            {
                return method;
            }

            return _boundMethods.GetOrAdd(new BoundMethodKey(method, target.GetType()), static key =>
            {
                //  only a member found by reflection is invoked as a method; a registered one is a delegate
                if (!DomReflection.IsSupported)
                {
                    throw DomReflection.NotSupported();
                }

                var name = key.Method.Name;
                var parameters = Array.ConvertAll(key.Method.GetParameters(), m => m.ParameterType);

                //  An explicit member is named after the interface it implements, e.g.
                //  System.Collections.Generic.IReadOnlyList<T>.get_Item.
                name = name.Substring(name.LastIndexOf('.') + 1);

                foreach (var type in key.TargetType.GetInterfaces())
                {
                    var candidate = type.GetMethod(name, parameters);

                    if (candidate != null && key.Method.ReturnType.IsAssignableFrom(candidate.ReturnType))
                    {
                        return candidate;
                    }
                }

                return key.Method;
            });
        }

        private static readonly ConcurrentDictionary<BoundMethodKey, MethodInfo> _boundMethods = new ConcurrentDictionary<BoundMethodKey, MethodInfo>();

        private readonly struct BoundMethodKey : IEquatable<BoundMethodKey>
        {
            public BoundMethodKey(MethodInfo method, Type targetType)
            {
                Method = method;
                TargetType = targetType;
            }

            public MethodInfo Method { get; }

            public Type TargetType { get; }

            public Boolean Equals(BoundMethodKey other) => Method == other.Method && TargetType == other.TargetType;

            public override Boolean Equals(Object obj) => obj is BoundMethodKey other && Equals(other);

            public override Int32 GetHashCode() => (Method.GetHashCode() * 397) ^ TargetType.GetHashCode();
        }

        /// <summary>
        /// Calls a static member of a DOM type on behalf of its constructor object. There is no
        /// receiver to pass on, unlike for the extension methods handled by Call.
        /// </summary>
        public static JsValue CallStatic(this EngineInstance instance, MethodInfo method, JsValue[] arguments)
        {
            try
            {
                var parameters = instance.BuildArgs(method, arguments);
                var description = MethodDescription.Of(method);
                return description.ToGiven(method.Invoke(null, parameters)).ToJsValue(instance, description);
            }
            catch (TargetInvocationException ex)
            {
                throw instance.ToScriptError(ex);
            }
        }

        //  a script inserted by the call runs before it returns, like in browsers
        private static void RunInsertedScripts(EngineInstance instance, List<IHtmlScriptElement> inserted)
        {
            if (inserted != null)
            {
                InsertedScripts.RunPrepared(instance, instance.Document, inserted);
            }
        }

        public static JsValue Call(this EngineInstance instance, MethodInfo method, JsValue thisObject, JsValue[] arguments)
        {
            if (method != null)
            {
                EngineInstance.Current = instance;
                IDomProxy nodeInstance;

                if (thisObject.Type == Types.Object && thisObject.AsObject() is IDomProxy node)
                {
                    nodeInstance = node;
                }
                else
                {
                    nodeInstance = instance.Window;
                }

                //  what a script did is complete before custom elements get to react to it
                var holdsReactions = CustomElementRegistry.IsInUse;

                if (holdsReactions)
                {
                    CustomElementRegistry.PushReactions();
                }

                try
                {
                    var description = MethodDescription.Of(method);

                    if (method.IsStatic)
                    {
                        var newArgs = new JsValue[arguments.Length + 1];
                        newArgs[0] = (JsValue)nodeInstance;
                        Array.Copy(arguments, 0, newArgs, 1, arguments.Length);
                        var parameters = instance.BuildArgs(method, newArgs);
                        var inserted = InsertedScripts.FindUnstarted(null, parameters);
                        var result = description.ToGiven(method.Invoke(null, parameters)).ToJsValue(instance, description);
                        RunInsertedScripts(instance, inserted);
                        return result;
                    }
                    else
                    {
                        var target = nodeInstance.Value;
                        var bound = BindToTarget(method, target);
                        var parameters = instance.BuildArgs(bound, arguments);
                        var inserted = InsertedScripts.FindUnstarted(target, parameters);
                        var result = description.ToGiven(bound.Invoke(target, parameters)).ToJsValue(instance, description);
                        RunInsertedScripts(instance, inserted);
                        return result;
                    }
                }
                catch (TargetInvocationException ex)
                {
                    throw instance.ToScriptError(ex);
                }
                finally
                {
                    if (holdsReactions)
                    {
                        CustomElementRegistry.PopReactions();
                    }
                }
            }

            return JsValue.Undefined;
        }
    }
}
