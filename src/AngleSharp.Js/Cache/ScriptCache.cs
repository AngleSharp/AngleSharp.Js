namespace AngleSharp.Js.Cache
{
    using Acornima;
    using Acornima.Ast;
    using Jint;
    using Jint.Runtime;
    using System;
    using System.Collections.Concurrent;
    using System.Linq;
    using System.Threading;

    /// <summary>
    /// Caches the parsed and analyzed form of scripts. A prepared script is
    /// documented by Jint as reusable and thread-safe, so the same one can serve
    /// every document that runs the same source with the same parsing options (the regex
    /// timeout, and if the source of functions is kept) - a
    /// page loading a library ends up parsing it once instead of once per document.
    /// </summary>
    static class ScriptCache
    {
        //  There is no bound on how many distinct scripts a process may see, so the least
        //  recently used ones make room for new ones. The limit is on the length of the sources,
        //  as what a prepared script takes grows with it: either a few dozen libraries or
        //  thousands of inline scripts fit.
        internal const Int32 Capacity = 2 * 1024 * 1024;

        //  What a script takes no matter how short it is, in the unit of the capacity.
        private const Int32 EntryCost = 512;

        private static readonly ConcurrentDictionary<ScriptKey, Entry> _scripts =
            new ConcurrentDictionary<ScriptKey, Entry>();

        private static readonly Object _changes = new Object();
        private static Int64 _size;
        private static Int64 _clock;

        /// <summary>
        /// Gets the prepared form of the given source. An invalid result means the
        /// source could not be prepared and should be handed to the engine as text,
        /// so that the engine reports the syntax error itself.
        /// </summary>
        public static Prepared<Script> GetOrCreate(String source, String sourceUrl, Position position, TimeSpan regexTimeout, Boolean retainFunctionSourceText = false)
        {
            var key = new ScriptKey(source, sourceUrl, position, regexTimeout, retainFunctionSourceText);

            if (_scripts.TryGetValue(key, out var entry))
            {
                entry.Touch();
                return entry.Script;
            }

            Prepared<Script> prepared;

            try
            {
                prepared = Engine.PrepareScript(source, sourceUrl, options: new ScriptPreparationOptions
                {
                    ParsingOptions = new ScriptParsingOptions { RegexTimeout = regexTimeout, SourceOffset = position, RetainFunctionSourceText = retainFunctionSourceText },
                });
            }
            catch (ScriptPreparationException)
            {
                return default;
            }

            Add(key, new Entry(prepared, source.Length + EntryCost));
            return prepared;
        }

        private static void Add(ScriptKey key, Entry entry)
        {
            lock (_changes)
            {
                if (_scripts.TryAdd(key, entry))
                {
                    _size += entry.Cost;

                    if (_size > Capacity)
                    {
                        Trim(entry);
                    }
                }
            }
        }

        //  Frees a quarter at once, so that a full cache isn't sorted for each new script. The
        //  script just added stays, even if it is larger than the capacity all by itself.
        private static void Trim(Entry added)
        {
            //  The times go on changing while this runs, so they are read once for the sorting.
            var candidates = _scripts.ToArray()
                .Where(m => !ReferenceEquals(m.Value, added))
                .OrderBy(m => m.Value.LastUsed);

            foreach (var candidate in candidates)
            {
                if (_size <= Capacity / 4 * 3)
                {
                    break;
                }

                if (_scripts.TryRemove(candidate.Key, out var removed))
                {
                    _size -= removed.Cost;
                }
            }
        }

        private sealed class Entry
        {
            private Int64 _lastUsed;

            public Entry(Prepared<Script> script, Int32 cost)
            {
                Script = script;
                Cost = cost;
                Touch();
            }

            public Prepared<Script> Script { get; }

            public Int32 Cost { get; }

            public Int64 LastUsed => Interlocked.Read(ref _lastUsed);

            public void Touch() => Interlocked.Exchange(ref _lastUsed, Interlocked.Increment(ref _clock));
        }

        private readonly struct ScriptKey : IEquatable<ScriptKey>
        {
            private readonly String _source;
            private readonly String _sourceUrl;
            private readonly Position _position;
            private readonly TimeSpan _regexTimeout;
            private readonly Boolean _retainFunctionSourceText;
            private readonly Int32 _hash;

            public ScriptKey(String source, String sourceUrl, Position position, TimeSpan regexTimeout, Boolean retainFunctionSourceText)
            {
                _retainFunctionSourceText = retainFunctionSourceText;
                _source = source ?? throw new ArgumentNullException(nameof(source));
                _sourceUrl = sourceUrl;
                _position = position;
                _regexTimeout = regexTimeout;

                //  kept, as hashing goes over the whole source and a miss asks for it twice
                _hash = (source.GetHashCode() * 397) ^ regexTimeout.GetHashCode();
            }

            public Boolean Equals(ScriptKey other) =>
                _hash == other._hash &&
                String.Equals(_source, other._source, StringComparison.Ordinal) &&
                String.Equals(_sourceUrl, other._sourceUrl, StringComparison.Ordinal) &&
                _position.Equals(other._position) &&
                _regexTimeout == other._regexTimeout &&
                _retainFunctionSourceText == other._retainFunctionSourceText;

            public override Boolean Equals(Object obj) => obj is ScriptKey other && Equals(other);

            public override Int32 GetHashCode() => _hash;
        }
    }
}
