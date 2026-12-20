namespace AngleSharp.Js
{
    using AngleSharp.Dom;
    using AngleSharp.Js.Cache;
    using Jint;
    using Jint.Native;
    using Jint.Native.Object;
    using Jint.Native.Symbol;
    using Jint.Runtime;
    using Jint.Runtime.Descriptors;
    using Jint.Runtime.Interop;
    using System;
    using System.Collections.Generic;
    using System.Reflection;

    sealed class DomConstructorInstance : Constructor
    {
        private readonly ConstructorInfo[] _constructors;
        private readonly RegisteredInterface _registered;
        private readonly EngineInstance _instance;
        private readonly ObjectInstance _objectPrototype;
        private readonly Type _type;

        public DomConstructorInstance(EngineInstance engine, ConstructorDefinition definition)
            : base(engine.Jint, definition.Name)
        {
            var toString = new ClrFunction(Engine, "toString", ToString);
            _objectPrototype = engine.GetDomPrototype(definition.Type);
            _instance = engine;
            _constructors = definition.Overloads;
            _registered = definition.Registered;
            _type = definition.Type;

            //  Jint's Constructor leaves the prototype at Object.prototype, which would make a
            //  DOM constructor the one function in the engine without call, apply or bind.
            Prototype = (ObjectInstance)engine.Jint.Intrinsics.Function.Get("prototype");

            FastSetProperty("toString", new PropertyDescriptor(toString, true, false, true));

            //  Nothing is written back onto the prototype. Its member layout declares
            //  "constructor" as a slot resolved on first read, and that read arrives here, so the
            //  two directions still meet at one object without this end having to reach over.
            SetOwnProperty("prototype", new PropertyDescriptor(_objectPrototype, false, false, false));

            if (_registered != null)
            {
                _registered.AddStaticMembers(engine, this);
            }
            else if (DomReflection.IsSupported)
            {
                AddStaticMembers(definition.Type.GetStaticMembers());
                AddConstants(engine.Libs.GetConstants(definition.Name));
            }
            else
            {
                throw DomReflection.NotSupported();
            }
        }

        private void AddConstants(IEnumerable<KeyValuePair<String, Double>> constants)
        {
            foreach (var constant in constants)
            {
                if (GetOwnProperty(constant.Key) == PropertyDescriptor.Undefined)
                {
                    SetOwnProperty(constant.Key, new PropertyDescriptor(JsNumber.Create(constant.Value), false, true, false));
                }
            }
        }

        private Boolean IsConstructible => _constructors.Length > 0 || (_registered != null && _registered.IsConstructible);

        private void AddStaticMembers(StaticMember[] members) => AddStaticMembers(_instance, this, members);

        /// <summary>
        /// Adds the static members of a type to its constructor, or to the object of a namespace.
        /// </summary>
        public static void AddStaticMembers(EngineInstance instance, ObjectInstance target, StaticMember[] members)
        {
            var engine = instance.Jint;

            foreach (var member in members)
            {
                var name = member.Name;

                if (member.IsAccessor)
                {
                    var getter = member.Getter;
                    var setter = member.Setter;
                    var get = getter == null ? null : new ClrFunction(engine, "get " + name, (_, arguments) => instance.CallStatic(getter, arguments));
                    var set = setter == null ? null : new ClrFunction(engine, "set " + name, (_, arguments) => instance.CallStatic(setter, arguments));
                    target.FastSetProperty(name, new GetSetPropertyDescriptor(get, set, true, true));
                }
                else
                {
                    var overloads = member.Overloads;
                    var function = new ClrFunction(engine, name, (_, arguments) => instance.CallStatic(overloads.SelectOverload(arguments), arguments));
                    target.FastSetProperty(name, new PropertyDescriptor(function, true, true, true));
                }
            }
        }

        /// <summary>
        /// Answers "instanceof" itself, because the prototype chain cannot always carry the
        /// answer: a mixin such as ParentNode has no class of its own to hang a prototype off,
        /// and the closed instantiations of IHtmlCollection&lt;T&gt; are separate types that a
        /// single prototype cannot stand for. Built on first ask - most types are never asked.
        /// </summary>
        public override PropertyDescriptor GetOwnProperty(JsValue property)
        {
            if (property == GlobalSymbolRegistry.HasInstance)
            {
                var descriptor = base.GetOwnProperty(property);

                if (descriptor == PropertyDescriptor.Undefined)
                {
                    var hasInstance = new ClrFunction(Engine, "[Symbol.hasInstance]", HasInstance, 1, PropertyFlag.Configurable);
                    descriptor = new PropertyDescriptor(hasInstance, false, false, false);
                    SetOwnProperty(property, descriptor);
                }

                return descriptor;
            }

            return base.GetOwnProperty(property);
        }

        private JsValue HasInstance(JsValue thisObject, JsValue[] arguments)
        {
            var value = arguments.Length > 0 ? arguments[0] : JsValue.Undefined;

            //  A class deriving from this one inherits this as a static member, while being of the
            //  type of a DOM object says nothing about being of that class.
            if (!ReferenceEquals(thisObject, this))
            {
                return IsInChainOf(value as ObjectInstance, thisObject.Get("prototype") as ObjectInstance) ? JsBoolean.True : JsBoolean.False;
            }

            if (value is IDomProxy node && IsInstance(node.DomType))
            {
                return JsBoolean.True;
            }

            //  Not a DOM object of this type, but something may still have been given this
            //  prototype - Object.create(HTMLDivElement.prototype) is an instance in a browser.
            return InheritsFromPrototype(value as ObjectInstance) ? JsBoolean.True : JsBoolean.False;
        }

        private Boolean IsInstance(Type type)
        {
            //  all the types a registration declared under the name, see DomRegistry.Type
            if (_registered != null)
            {
                return _registered.IsInstance(type);
            }

            if (_type.IsAssignableFrom(type))
            {
                return true;
            }

            if (!DomReflection.IsSupported)
            {
                throw DomReflection.NotSupported();
            }

            //  IHtmlCollection<T> is exposed as HTMLCollection, so an instance of any of its
            //  closed forms answers to it.
            if (_type.GetTypeInfo().IsGenericTypeDefinition)
            {
                foreach (var contract in type.GetTypeInfo().ImplementedInterfaces)
                {
                    if (contract.GetTypeInfo().IsGenericType && contract.GetGenericTypeDefinition() == _type)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static Boolean IsInChainOf(ObjectInstance obj, ObjectInstance prototype)
        {
            while (obj != null && prototype != null)
            {
                obj = obj.Prototype;

                if (ReferenceEquals(obj, prototype))
                {
                    return true;
                }
            }

            return false;
        }

        private Boolean InheritsFromPrototype(ObjectInstance obj)
        {
            while (obj != null)
            {
                obj = obj.Prototype;

                if (ReferenceEquals(obj, _objectPrototype))
                {
                    return true;
                }
            }

            return false;
        }

        public override ObjectInstance Construct(JsValue[] arguments, JsValue newTarget)
        {
            //  a class deriving from an element is about the element of that class
            if (newTarget != null && !ReferenceEquals(newTarget, this) && !newTarget.IsUndefined() && typeof(IElement).IsAssignableFrom(_type))
            {
                return _instance.ConstructCustomElement(newTarget);
            }

            if (!IsConstructible)
            {
                throw new JavaScriptException(_instance.Jint.Intrinsics.TypeError, "Illegal constructor.");
            }

            if (_registered != null)
            {
                //  outside the try below, which would turn the error a script sees into a bare one
                return WithPrototypeOf(_instance.GetDomNode(_registered.Construct(_instance, arguments)), newTarget);
            }

            try
            {
                var constructor = _constructors.Length == 1 ? _constructors[0] : _constructors.SelectOverload(arguments);
                var parameters = _instance.BuildArgs(constructor, arguments);
                var obj = constructor.Invoke(parameters);
                return WithPrototypeOf(_instance.GetDomNode(obj), newTarget);
            }
            catch (TargetInvocationException ex)
            {
                throw _instance.ToScriptError(ex);
            }
            catch
            {
                throw new JavaScriptException(_instance.Jint.Intrinsics.Error);
            }
        }

        //  A class deriving from it has the instance on its prototype chain.
        private ObjectInstance WithPrototypeOf(ObjectInstance node, JsValue newTarget)
        {
            if (newTarget is ObjectInstance derived && !ReferenceEquals(derived, this) && derived.Get("prototype") is ObjectInstance prototype)
            {
                node.Prototype = prototype;
            }

            return node;
        }

        protected override JsValue Call(JsValue thisObject, JsValue[] arguments)
        {
            if (IsConstructible)
            {
                throw new JavaScriptException("Only call the constructor with the new keyword.");
            }

            return Construct(arguments, null);
        }

        private JsValue ToString(JsValue thisObj, JsValue[] arguments) => ToString();
    }
}
