namespace AngleSharp.Js
{
    using AngleSharp.Js.Cache;
    using Jint;
    using Jint.Native.Object;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;

    sealed class PrototypeCache
    {
        private readonly ConcurrentDictionary<Type, ObjectInstance> _prototypes;
        private readonly ConcurrentDictionary<Type, Type> _canonicalTypes;
        private readonly LibrarySet _libs;
        private readonly JsDomSurface _surface;

        public PrototypeCache(Engine engine, LibrarySet libs, JsDomSurface surface = null)
        {
            _prototypes = new ConcurrentDictionary<Type, ObjectInstance>
            {
                [typeof(Object)] = engine.Intrinsics.Object.PrototypeObject,
            };
            _canonicalTypes = new ConcurrentDictionary<Type, Type>();
            _libs = libs;
            _surface = surface;
        }

        public ObjectInstance GetOrCreate(Type type, Func<Type, ObjectInstance> creator) =>
            _prototypes.GetOrAdd(Canonicalize(type), creator.Invoke);

        //  Memoized per engine rather than globally: the set of libraries a document uses is what
        //  decides the outcome, and that is fixed for an engine but not for the process.
        public Type Canonicalize(Type type) =>
            _canonicalTypes.GetOrAdd(type, m => _surface != null ? _surface.Canonicalize(m) : DomReflection.IsSupported ? m.GetDomPrototypeType(_libs.Assemblies) : throw DomReflection.NotSupported());
    }
}
