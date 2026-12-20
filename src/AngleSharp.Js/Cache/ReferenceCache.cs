namespace AngleSharp.Js
{
    using Jint.Native.Object;
    using System;
    using System.Runtime.CompilerServices;

    sealed class ReferenceCache
    {
        private readonly ConditionalWeakTable<Object, ObjectInstance> _references;

        private readonly ConditionalWeakTable<Object, ObjectInstance>.CreateValueCallback _creator;

        public ReferenceCache(Func<Object, ObjectInstance> creator)
        {
            //  kept, as a delegate per lookup would be allocated for every object script reads
            _creator = creator.Invoke;
            _references = new ConditionalWeakTable<Object, ObjectInstance>();
        }

        public ObjectInstance GetOrCreate(Object obj) =>
            _references.GetValue(obj, _creator);
    }
}
