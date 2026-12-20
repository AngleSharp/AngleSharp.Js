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
        private readonly Func<Type, ObjectInstance> _creator;
        private readonly Func<Type, Type> _canonicalize;

        //  The set of libraries a document uses is what decides the outcome, so engines with the
        //  same set share it; a registered surface is shared and keeps its own.
        private static readonly ConcurrentDictionary<LibrarySet, ConcurrentDictionary<Type, Type>> _canonicalTypesOfLibraries =
            new ConcurrentDictionary<LibrarySet, ConcurrentDictionary<Type, Type>>();

        public PrototypeCache(Engine engine, LibrarySet libs, Func<Type, ObjectInstance> creator, JsDomSurface surface = null)
        {
            _creator = creator;
            _prototypes = new ConcurrentDictionary<Type, ObjectInstance>
            {
                [typeof(Object)] = engine.Intrinsics.Object.PrototypeObject,
            };

            if (surface != null)
            {
                _canonicalize = surface.Canonicalize;
            }
            else
            {
                _canonicalTypes = _canonicalTypesOfLibraries.GetOrAdd(libs, static _ => new ConcurrentDictionary<Type, Type>());
                _canonicalize = type => DomReflection.IsSupported ? type.GetDomPrototypeType(libs.Assemblies) : throw DomReflection.NotSupported();
            }
        }

        public ObjectInstance GetOrCreate(Type type) => _prototypes.GetOrAdd(Canonicalize(type), _creator);

        public Type Canonicalize(Type type) =>
            _canonicalTypes != null ? _canonicalTypes.GetOrAdd(type, _canonicalize) : _canonicalize.Invoke(type);
    }
}
