namespace AngleSharp.Js.Cache
{
    using AngleSharp.Attributes;
    using AngleSharp.Dom;
    using AngleSharp.Text;
    using Jint;
    using Jint.Native;
    using Jint.Native.Object;
    using Jint.Runtime;
    using Jint.Runtime.Interop;
    using System;
    using System.Diagnostics.CodeAnalysis;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;

    /// <summary>
    /// Holds the member layout of every DOM type the process has met, so that reflecting over a
    /// type tree happens once rather than once per engine.
    /// </summary>
    /// <remarks>
    /// The key is the type together with the engine's library set, because the member set is not
    /// a property of the type alone - loading AngleSharp.Css gives an element members it does not
    /// otherwise have. Shapes are cheap to have several of, so a second configuration simply gets
    /// a second one.
    /// </remarks>
    [RequiresUnreferencedCode(DomReflection.Message)]
    [RequiresDynamicCode(DomReflection.Message)]
    static class DomShapeCache
    {
        private static readonly ConcurrentDictionary<ShapeKey, DomShape> _shapes = new();
        private static HashSet<String> _reservedNames;

        public static DomShape GetOrCreate(Type type, LibrarySet libs, Engine engine)
        {
            var key = new ShapeKey(type, libs);

            if (_shapes.TryGetValue(key, out var shape))
            {
                return shape;
            }

            //  Built outside GetOrAdd: the factory overload taking state is not available on
            //  netstandard2.0, and a closure per call would be paid by every lookup, hit or not.
            return _shapes.GetOrAdd(key, new DomShapeBuilder(type, libs, GetReservedNames(engine)).Build(engine));
        }

        /// <summary>
        /// The names a member of a DOM type used to be skipped for.
        /// </summary>
        /// <remarks>
        /// Registration used to probe the half-built prototype with HasProperty to decide whether
        /// to skip a member, and at that moment the object's chain was still Object.prototype - so
        /// a DOM member named "toString" was silently dropped. A builder has no object to probe, so
        /// the names are read off the engine instead of copied into this file, which keeps the rule
        /// tied to what Jint's Object.prototype actually carries. They are the same in every
        /// engine, so two threads racing here compute the same set and either answer is right.
        /// </remarks>
        private static HashSet<String> GetReservedNames(Engine engine)
        {
            var reserved = _reservedNames;

            if (reserved == null)
            {
                var keys = engine.Intrinsics.Object.PrototypeObject.GetOwnPropertyKeys(Types.String);
                reserved = new HashSet<String>(StringComparer.Ordinal);

                for (var i = 0; i < keys.Count; i++)
                {
                    reserved.Add(keys[i].ToString());
                }

                _reservedNames = reserved;
            }

            return reserved;
        }

        private readonly struct ShapeKey : IEquatable<ShapeKey>
        {
            private readonly Type _type;
            private readonly LibrarySet _libs;

            public ShapeKey(Type type, LibrarySet libs)
            {
                _type = type;
                _libs = libs;
            }

            public Boolean Equals(ShapeKey other) => _type == other._type && _libs.Equals(other._libs);

            public override Boolean Equals(Object obj) => obj is ShapeKey other && Equals(other);

            public override Int32 GetHashCode() => (_type.GetHashCode() * 397) ^ _libs.GetHashCode();
        }
    }

    /// <summary>
    /// Turns the DOM attributes of one type into the member layout its prototype is built from.
    /// </summary>
    /// <remarks>
    /// The walk is the one the per-engine registration used to do, member for member and in the
    /// same order, because the order decides which of two members of the same name survives.
    /// What changed is where the answer goes: into a declaration that any engine can instantiate,
    /// which forces every member implementation to derive its engine from the receiver rather
    /// than close over one.
    /// </remarks>
    [RequiresUnreferencedCode(DomReflection.Message)]
    [RequiresDynamicCode(DomReflection.Message)]
    sealed class DomShapeBuilder
    {
        private const String ConstructorName = "constructor";
        private const String ToStringName = "toString";
        private const String ClrToStringName = "ToString";

        private readonly Type _type;
        private readonly Type _baseType;
        private readonly String _name;
        private readonly LibrarySet _libs;
        private readonly HashSet<String> _reserved;
        private readonly Boolean _perRealmMethods;
        private readonly List<String> _order;
        private readonly Dictionary<String, Member> _members;
        private readonly Dictionary<String, Type> _methodOwners;

        private Indexer _numericIndexer;
        private Indexer _stringIndexerGetter;
        private Indexer _stringIndexerSetter;

        public DomShapeBuilder(Type type, LibrarySet libs, HashSet<String> reserved)
        {
            _type = type;
            _baseType = type.GetTypeInfo().BaseType ?? typeof(Object);
            _name = type.GetOfficialName(_baseType);
            _libs = libs;
            _reserved = reserved;
            _order = new List<String>();
            _members = new Dictionary<String, Member>(StringComparer.Ordinal);
            _methodOwners = new Dictionary<String, Type>(StringComparer.Ordinal);

            //  The window's members are the one set a script reaches without naming a receiver:
            //  they are copied onto the global object, and a bare "alert('hi')" calls with no
            //  "this" at all. A shared implementation has nothing else to derive its engine from,
            //  so the window's methods keep an engine of their own - see Member.Declare.
            _perRealmMethods = typeof(IWindow).GetTypeInfo().IsAssignableFrom(type.GetTypeInfo());
        }

        public DomShape Build(Engine engine)
        {
            SetAllMembers(_type);
            SetAddedOverloads();
            SetExtensionMembers();
            SetStringifier();

            var constructor = _type.GetConstructorDefinition(_libs.Assemblies);
            var builder = new JsObjectShape.Builder();
            var inherited = GetInheritedMembers(engine);

            if (_name != null)
            {
                builder.ToStringTag(_name);
            }

            for (var i = 0; i < _order.Count; i++)
            {
                var name = _order[i];

                //  "constructor" was written after the members and overrode one of the same name;
                //  the slot below has taken that role over, so a member claiming it gives way.
                if (constructor != null && String.Equals(name, ConstructorName, StringComparison.Ordinal))
                {
                    continue;
                }

                var member = _members[name];

                //  What the prototype above holds is found there, so that patching a member of
                //  Element.prototype reaches a div, as pages (polyfills in particular) expect.
                if (inherited == null || !inherited.TryGetValue(name, out var other) || !member.IsSameAs(other))
                {
                    member.Declare(builder, name, _perRealmMethods);
                }
                else if (_perRealmMethods)
                {
                    member.DeclareInherited(builder, name);
                }
            }

            //  The constants are on the prototype as well, so that a node knows them (node.ELEMENT_NODE).
            foreach (var constant in _libs.Assemblies.GetConstants(_name))
            {
                if (!_members.ContainsKey(constant.Key) && !String.Equals(constant.Key, ConstructorName, StringComparison.Ordinal))
                {
                    builder.Constant(constant.Key, JsNumber.Create(constant.Value), true);
                }
            }

            if (constructor != null)
            {
                //  The attributes an eagerly written constructor had, and still resolved on first
                //  read: a document names a handful of the types an assembly exposes.
                builder.PerRealmSlot(ConstructorName, DomPrototypeState.CreateConstructor, enumerable: false, writable: true, configurable: true);
            }

            var indexers = _numericIndexer != null || _stringIndexerGetter != null || _stringIndexerSetter != null
                ? new DomIndexers(_numericIndexer, _stringIndexerGetter, _stringIndexerSetter,
                    typeof(IStringMap).IsAssignableFrom(_type) ? DomIndexers.ToDatasetName : null)
                : null;

            return new DomShape(_type, _baseType, _name, builder.Build(), indexers, constructor, _members);
        }

        private IReadOnlyDictionary<String, Member> GetInheritedMembers(Engine engine)
        {
            var type = _baseType.GetDomPrototypeType(_libs.Assemblies);
            return type != typeof(Object) && type != _type ? DomShapeCache.GetOrCreate(type, _libs, engine).Members : null;
        }


        /// <summary>
        /// A library can add overloads to a method of the DOM (e.g. addEventListener with options),
        /// as an interface can't get them without breaking who implements it. The members found for a
        /// type include the inherited ones, so that is about the names of everything it is derived from.
        /// </summary>
        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        private void SetAddedOverloads()
        {
            var names = new HashSet<String>(_type.GetTypeTree()
                .SelectMany(m => m.GetTypeInfo().GetCustomAttributes<DomNameAttribute>())
                .Select(m => m.OfficialName), StringComparer.Ordinal);

            foreach (var type in _libs.Assemblies.SelectMany(m => m.ExportedTypes))
            {
                var typeInfo = type.GetTypeInfo();

                if (typeInfo.IsAbstract && typeInfo.IsSealed && typeInfo.GetCustomAttributes<DomExposedAttribute>().Any(m => names.Contains(m.Target)))
                {
                    foreach (var entry in typeInfo.DeclaredMethods.GetExtensions())
                    {
                        if (entry.Value.Other != null && _members.TryGetValue(entry.Key, out var declared) && declared is MethodMember member && member.IsOfInstance)
                        {
                            foreach (var overload in entry.Value.Overloads)
                            {
                                member.Add(overload);
                            }
                        }
                    }
                }
            }
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        private void SetExtensionMembers()
        {
            if (_name == null)
            {
                return;
            }

            var own = typeof(DomShapeBuilder).GetTypeInfo().Assembly;
            var types = _libs.Assemblies.GetExtensionTypes(_name).ToList();

            //  The members this library brings itself are partly stubs standing in for a missing
            //  layout (offsetHeight is 0, ...), so a library implementing them (the renderer) wins.
            foreach (var type in types.Where(m => m.GetTypeInfo().Assembly != own).Concat(types.Where(m => m.GetTypeInfo().Assembly == own)))
            {
                var typeInfo = type.GetTypeInfo();
                SetExtensionMethods(typeInfo.DeclaredMethods);
            }
        }

        /// <summary>
        /// A WebIDL stringifier (URL, Location, DOMTokenList, ...) has no attribute to find it by,
        /// because its C# counterpart is overriding ToString - which only such types do. Without
        /// it the type would answer with its tag, as in String(new URLSearchParams('a=1')).
        /// </summary>
        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        private void SetStringifier()
        {
            if (_name != null && !_members.ContainsKey(ToStringName) && _type.GetTypeInfo().IsClass)
            {
                var method = _type.GetMethod(ClrToStringName, Type.EmptyTypes);

                if (method != null && method.DeclaringType != typeof(Object))
                {
                    Define(ToStringName, new MethodMember(method));
                }
            }
        }

        [RequiresUnreferencedCode(DomReflection.Message)]
        [RequiresDynamicCode(DomReflection.Message)]
        private void SetAllMembers(Type parentType)
        {
            foreach (var type in parentType.GetTypeTree())
            {
                var typeInfo = type.GetTypeInfo();
                SetNormalProperties(typeInfo.DeclaredProperties);
                SetNormalMethods(typeInfo.DeclaredMethods);
                SetNormalEvents(typeInfo.DeclaredEvents);
            }
        }

        private void SetNormalEvents(IEnumerable<EventInfo> eventInfos)
        {
            foreach (var eventInfo in eventInfos)
            {
                foreach (var m in eventInfo.GetCustomAttributes<DomNameAttribute>())
                {
                    SetEvent(m.OfficialName, eventInfo.AddMethod, eventInfo.RemoveMethod);
                }
            }
        }

        private void SetExtensionMethods(IEnumerable<MethodInfo> methods)
        {
            foreach (var entry in methods.GetExtensions())
            {
                var name = entry.Key;
                var value = entry.Value;

                if (IsDeclared(name))
                {
                    // skip
                }
                else if (value.Adder != null && value.Remover != null)
                {
                    SetEvent(name, value.Adder, value.Remover);
                }
                else if (value.Getter != null || value.Setter != null)
                {
                    SetProperty(name, value.Getter, value.Setter, value.Forward);
                }
                else if (value.Other != null)
                {
                    if (!IsDeclared(name))
                    {
                        Define(name, new MethodMember(value.Overloads.ToArray()));
                    }
                }
            }
        }

        private void SetNormalProperties(IEnumerable<PropertyInfo> properties)
        {
            foreach (var property in properties)
            {
                //  A static member belongs to the constructor, see DomConstructorInstance.
                if ((property.GetMethod ?? property.SetMethod).IsStatic)
                {
                    continue;
                }

                var indexParameters = property.GetIndexParameters();
                var accessor = property.GetCustomAttribute<DomAccessorAttribute>()?.Type;
                var putsForward = property.GetCustomAttribute<DomPutForwardsAttribute>();
                var sameObject = property.GetCustomAttribute<DomSameObjectAttribute>() != null;
                var names = property
                    .GetCustomAttributes<DomNameAttribute>()
                    .Select(m => m.OfficialName)
                    .ToArray();

                if (accessor == Accessors.Method)
                {
                    // property decorated with Method accessor, so we need to treat it as a method, not a property

                    if (property.GetMethod == null)
                    {
                        throw new InvalidOperationException("Getter not found.");
                    }

                    foreach (var name in names)
                    {
                        SetMethod(name, property.GetMethod);
                    }

                    // methods were set, so continue with the next property
                    continue;
                }

                var isIndexedAccessor = accessor.HasValue && (accessor.Value & (Accessors.Getter | Accessors.Setter)) != 0;

                if (isIndexedAccessor || Array.Exists(names, m => m.Is("item")))
                {
                    SetIndexer(property, indexParameters);
                }

                if (indexParameters.Length > 0)
                {
                    //  A named indexer is a getter operation in WebIDL (getter Node? item(index)),
                    //  so its name is a method taking the index - an accessor could never receive it.
                    if (property.GetMethod != null)
                    {
                        foreach (var name in names)
                        {
                            SetMethod(name, property.GetMethod);
                        }
                    }

                    continue;
                }

                foreach (var name in names)
                {
                    SetProperty(name, property.GetMethod, property.SetMethod, putsForward, sameObject);
                }
            }
        }

        private void SetNormalMethods(IEnumerable<MethodInfo> methods)
        {
            foreach (var method in methods)
            {
                //  A static member belongs to the constructor, see DomConstructorInstance.
                if (method.IsStatic)
                {
                    continue;
                }

                foreach (var m in method.GetCustomAttributes<DomNameAttribute>())
                {
                    SetMethod(m.OfficialName, method);
                }
            }
        }

        private void SetEvent(String name, MethodInfo adder, MethodInfo remover) =>
            Define(name, new EventMember(new DomEventDefinition(adder, remover)));

        private void SetProperty(String name, MethodInfo getter, MethodInfo setter, DomPutForwardsAttribute putsForward, Boolean sameObject = false) =>
            Define(name, new PropertyMember(getter, setter, putsForward, sameObject));

        private void SetIndexer(PropertyInfo property, ParameterInfo[] indexParameters)
        {
            if (indexParameters.Length != 1)
            {
                return;
            }

            var getter = property.GetMethod;
            var setter = property.SetMethod;

            if (indexParameters[0].ParameterType == typeof(Int32))
            {
                if (getter != null)
                {
                    _numericIndexer = new Indexer(getter);
                }
            }
            else if (indexParameters[0].ParameterType == typeof(String))
            {
                if (getter != null)
                {
                    _stringIndexerGetter = new Indexer(getter);
                }

                if (setter != null)
                {
                    _stringIndexerSetter = new Indexer(setter);
                }
            }
        }

        private void SetMethod(String name, MethodInfo method)
        {
            if (!IsDeclared(name))
            {
                Define(name, new MethodMember(method));
                _methodOwners[name] = method.DeclaringType;
            }
            else if (_members.TryGetValue(name, out var member) && member is MethodMember existing &&
                _methodOwners.TryGetValue(name, out var owner) && owner == method.DeclaringType)
            {
                //  Only within one type: a method of the same name further up the tree is hidden
                //  by the one found first, it does not become an overload of it.
                existing.Add(method);
            }
        }

        //  What HasProperty answered while the members were being written onto a half-built
        //  prototype: the names declared so far, plus the ones its chain already carried.
        private Boolean IsDeclared(String name) => _members.ContainsKey(name) || _reserved.Contains(name);

        //  A member replacing one of the same name keeps its position, the way rewriting a
        //  dictionary entry did - the order is what a key enumeration reports.
        private void Define(String name, Member member)
        {
            if (!_members.ContainsKey(name))
            {
                _order.Add(name);
            }

            _members[name] = member;
        }

        /// <summary>
        /// One member of a DOM type, as much of it as is the same for every engine.
        /// </summary>
        internal abstract class Member
        {
            public abstract void Declare(JsObjectShape.Builder builder, String name, Boolean perRealm);

            public abstract Boolean IsSameAs(Member other);

            //  What the window inherits has to be there for the global object all the same.
            public virtual void DeclareInherited(JsObjectShape.Builder builder, String name) =>
                Declare(builder, name, true);
        }

        private sealed class MethodMember : Member
        {
            private MethodInfo[] _overloads;

            public MethodMember(params MethodInfo[] overloads)
            {
                _overloads = overloads;
            }

            //  What was added doesn't count, so that adding goes on from there.
            public Boolean IsOfInstance => _overloads.Any(m => !m.IsStatic);

            public void Add(MethodInfo method) => _overloads = _overloads.Concat(new[] { method }).ToArray();

            public override Boolean IsSameAs(Member other) =>
                other is MethodMember method && _overloads.SequenceEqual(method._overloads);

            //  A bare addEventListener(...) has no receiver to find its engine by, so the window
            //  needs a function of its own, which still asks EventTarget.prototype for the method:
            //  it may have been patched there.
            public override void DeclareInherited(JsObjectShape.Builder builder, String name) =>
                builder.PerRealmSlot(
                    name,
                    prototype =>
                    {
                        var instance = DomPrototypeState.Of(prototype).Instance;
                        return new ClrFunction(instance.Jint, name, (thisObject, arguments) =>
                            instance.Jint.Call(prototype.Prototype.Get(name), thisObject.IsObject() ? thisObject : instance.Window, arguments));
                    },
                    enumerable: true,
                    writable: true,
                    configurable: true);

            public override void Declare(JsObjectShape.Builder builder, String name, Boolean perRealm)
            {
                if (_overloads.Length > 1)
                {
                    DeclareOverloads(builder, name, perRealm);
                    return;
                }

                var method = _overloads[0];

                if (perRealm)
                {
                    //  A window method may be called with no receiver at all, so it is the one
                    //  kind of member that cannot find its engine and has to be handed one.
                    builder.PerRealmSlot(
                        name,
                        prototype => Bind(prototype, name, method),
                        enumerable: true,
                        writable: true,
                        configurable: true);
                }
                else
                {
                    builder.Method(
                        name,
                        (thisObject, arguments) => EngineExtensions.CallShared(method, thisObject, arguments),
                        length: 0,
                        enumerable: true,
                        writable: true,
                        configurable: true);
                }
            }

            private static JsValue Bind(ObjectInstance prototype, String name, MethodInfo method)
            {
                var instance = DomPrototypeState.Of(prototype).Instance;
                return new ClrFunction(instance.Jint, name, (thisObject, arguments) =>
                    instance.Call(method, thisObject, arguments));
            }

            //  The overload is picked per call from the arguments, as WebIDL's overload
            //  resolution does.
            private void DeclareOverloads(JsObjectShape.Builder builder, String name, Boolean perRealm)
            {
                var overloads = _overloads;

                if (perRealm)
                {
                    builder.PerRealmSlot(
                        name,
                        prototype =>
                        {
                            var instance = DomPrototypeState.Of(prototype).Instance;
                            return new ClrFunction(instance.Jint, name, (thisObject, arguments) =>
                                instance.Call(overloads.SelectOverload(arguments), thisObject, arguments));
                        },
                        enumerable: true,
                        writable: true,
                        configurable: true);
                }
                else
                {
                    builder.Method(
                        name,
                        (thisObject, arguments) => EngineExtensions.CallShared(overloads.SelectOverload(arguments), thisObject, arguments),
                        length: 0,
                        enumerable: true,
                        writable: true,
                        configurable: true);
                }
            }
        }

        private sealed class PropertyMember : Member
        {
            private readonly MethodInfo _getter;
            private readonly MethodInfo _setter;
            private readonly DomPutForwardsAttribute _putsForward;
            private readonly Boolean _sameObject;

            public PropertyMember(MethodInfo getter, MethodInfo setter, DomPutForwardsAttribute putsForward, Boolean sameObject)
            {
                _getter = getter;
                _setter = setter;
                _putsForward = putsForward;
                _sameObject = sameObject;
            }

            public override Boolean IsSameAs(Member other) =>
                other is PropertyMember property && _getter == property._getter && _setter == property._setter &&
                _putsForward == property._putsForward && _sameObject == property._sameObject;

            //  Both halves are declared even when only one accessor exists, because that is what
            //  a pair of ClrFunctions over a null MethodInfo used to be: present, and answering
            //  undefined. An accessor is reached through the object it is read from, so unlike a
            //  method it always has a receiver to derive its engine from - the global object
            //  itself when a script names a window member bare.
            public override void Declare(JsObjectShape.Builder builder, String name, Boolean perRealm)
            {
                var getter = _getter;
                var setter = _setter;
                var putsForward = _putsForward;
                var read = _sameObject
                    ? (Func<JsValue, JsValue[], JsValue>)((thisObject, arguments) => EngineExtensions.CallSameObject(getter, thisObject))
                    : ((thisObject, arguments) => EngineExtensions.CallShared(getter, thisObject, arguments));

                //  The forwarding case is decided here rather than per write: it is rare, and the
                //  ordinary setter is on the hot path for every attribute a script assigns.
                var write = putsForward == null
                    ? (Func<JsValue, JsValue[], JsValue>)((thisObject, arguments) => EngineExtensions.CallShared(setter, thisObject, arguments))
                    : ((thisObject, arguments) => Forward(getter, putsForward, thisObject, arguments));

                builder.Accessor(
                    name,
                    read,
                    write,
                    enumerable: true,
                    configurable: true);
            }

            private static JsValue Forward(MethodInfo getter, DomPutForwardsAttribute putsForward, JsValue thisObject, JsValue[] arguments)
            {
                if (!DomReflection.IsSupported)
                {
                    throw DomReflection.NotSupported();
                }

                var instance = thisObject.GetEngineInstance() ?? throw new JavaScriptException("Illegal invocation.");
                var ep = Array.Empty<Object>();
                var that = thisObject as IDomProxy ?? instance.Window;
                var target = getter.Invoke(that.Value, ep);
                var propName = putsForward.PropertyName;
                var prop = getter.ReturnType
                    .GetInheritedProperties()
                    .FirstOrDefault(m => m.GetCustomAttributes<DomNameAttribute>().Any(n => n.OfficialName.Is(propName)));
                var args = instance.BuildArgs(prop.SetMethod, arguments);
                prop.SetMethod.Invoke(target, args);
                return prop.GetMethod.Invoke(target, ep).ToJsValue(instance);
            }
        }

        private sealed class EventMember : Member
        {
            private readonly DomEventDefinition _definition;

            public EventMember(DomEventDefinition definition)
            {
                _definition = definition;
            }

            public override Boolean IsSameAs(Member other) =>
                other is EventMember member && _definition.IsSameAs(member._definition);

            public override void Declare(JsObjectShape.Builder builder, String name, Boolean perRealm) =>
                builder.Accessor(name, _definition.GetHandler, _definition.SetHandler, enumerable: true, configurable: true);
        }
    }
}
