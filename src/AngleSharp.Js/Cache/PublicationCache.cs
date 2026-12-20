namespace AngleSharp.Js.Cache
{
    using Jint.Native.Object;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using System.Linq;

    /// <summary>
    /// Holds what each set of libraries publishes on the window, so that only the first document
    /// using the set walks the exported types, which are thousands of which few publish anything.
    /// </summary>
    /// <remarks>
    /// The key is the whole set and not the single library, as the namespaces of one library
    /// decide where the types of another one are published.
    /// </remarks>
    [RequiresUnreferencedCode(DomReflection.Message)]
    [RequiresDynamicCode(DomReflection.Message)]
    static class PublicationCache
    {
        private static readonly ConcurrentDictionary<LibrarySet, LibraryPublication[]> _publications = new();

        /// <summary>
        /// Gets what the libraries publish, in the order of the libraries.
        /// </summary>
        public static LibraryPublication[] GetPublications(this LibrarySet libs) =>
            _publications.GetOrAdd(libs, static set =>
            {
                var namespaces = set.Assemblies.GetDomNamespaces();
                return set.Assemblies.Select(m => Create(m.ExportedTypes.ToArray(), namespaces)).ToArray();
            });

        private static LibraryPublication Create(Type[] types, ICollection<String> namespaces)
        {
            var enums = types.Select(m => m.GetEnumLiteralDefinition()).Where(m => m != null);

            //  A mixin has no name of its own for scripts, and what a namespace holds is found there.
            var exposed = types.Where(m => !m.HasNoInterfaceObject() && m.GetDomNamespace(namespaces) == null);
            var constructors = EngineExtensions.SelectConstructors(exposed)
                .Select(m => new PublishedConstructor(m.Key, m.Value, m.Value.Type.IsDomNamespace()));
            var actions = types.Select(m => m.GetConstructorFunctionAction())
                .Concat(types.Select(m => m.GetInstanceAction()))
                .Where(m => m != null);

            return new LibraryPublication(enums.ToArray(), constructors.ToArray(), actions.ToArray());
        }
    }

    /// <summary>
    /// What one library publishes on the window, none of which belongs to an engine.
    /// </summary>
    sealed class LibraryPublication
    {
        public LibraryPublication(EnumLiteralDefinition[] enums, PublishedConstructor[] constructors, Action<EngineInstance, ObjectInstance>[] actions)
        {
            Enums = enums;
            Constructors = constructors;
            Actions = actions;
        }

        public EnumLiteralDefinition[] Enums { get; }

        public PublishedConstructor[] Constructors { get; }

        /// <summary>
        /// Gets what publishes the constructor functions, followed by what publishes the instances.
        /// </summary>
        public Action<EngineInstance, ObjectInstance>[] Actions { get; }
    }

    readonly struct PublishedConstructor
    {
        public PublishedConstructor(String name, ConstructorDefinition definition, Boolean isNamespace)
        {
            Name = name;
            Definition = definition;
            IsNamespace = isNamespace;
        }

        public String Name { get; }

        public ConstructorDefinition Definition { get; }

        public Boolean IsNamespace { get; }
    }
}
