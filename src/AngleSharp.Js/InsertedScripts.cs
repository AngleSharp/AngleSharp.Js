namespace AngleSharp.Js
{
    using AngleSharp.Dom;
    using AngleSharp.Html.Dom;
    using AngleSharp.Io;
    using Jint.Native;
    using Jint.Runtime;
    using System;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    /// <summary>
    /// Runs a script that script inserts (e.g. by <c>head.appendChild(script)</c> with its text)
    /// before the insertion returns, as browsers do. AngleSharp prepares such a script during the
    /// insertion, but evaluates it later, as a task of the event loop - after the script inserting
    /// it, which may look at what it did right away (MediaWiki evaluates the modules it cached in
    /// localStorage this way, and fetches the ones still missing right after).
    /// </summary>
    static class InsertedScripts
    {
        private static readonly ConditionalWeakTable<IHtmlScriptElement, Object> Ran = new ConditionalWeakTable<IHtmlScriptElement, Object>();

        /// <summary>
        /// Finds the scripts a call of a DOM member may insert: its target, or its arguments, as
        /// far as AngleSharp did not prepare them yet.
        /// </summary>
        public static List<IHtmlScriptElement> FindUnstarted(Object target, Object[] arguments)
        {
            var search = new Search(target);
            AddArguments(arguments, 0, ref search);
            return search.Found;
        }

        /// <summary>
        /// Finds the scripts a call of an extension method may insert, whose target is the first
        /// of the arguments.
        /// </summary>
        public static List<IHtmlScriptElement> FindUnstarted(Object[] arguments)
        {
            if (arguments.Length == 0)
            {
                return null;
            }

            var search = new Search(arguments[0]);
            AddArguments(arguments, 1, ref search);
            return search.Found;
        }

        private static void AddArguments(Object[] arguments, Int32 start, ref Search search)
        {
            for (var i = start; i < arguments.Length; i++)
            {
                var argument = arguments[i];

                if (argument is Array items)
                {
                    foreach (var item in items)
                    {
                        Add(item, ref search);
                    }
                }
                else
                {
                    Add(argument, ref search);
                }
            }
        }

        /// <summary>
        /// Finds the scripts a call of a registered member may insert, from the arguments as
        /// script passed them: what is inserted is a node, so it arrives as its proxy and needs
        /// no conversion to be found.
        /// </summary>
        public static List<IHtmlScriptElement> FindUnstarted(Object target, JsValue[] arguments)
        {
            var search = new Search(target);

            for (var i = 0; i < arguments.Length; i++)
            {
                if (arguments[i] is IDomProxy proxy)
                {
                    Add(proxy.Value, ref search);
                }
            }

            return search.Found;
        }

        /// <summary>
        /// Runs the scripts AngleSharp prepared during the call (see <see cref="FindUnstarted(Object, Object[])"/>),
        /// which are of the document of the engine and have their text. AngleSharp's evaluation of
        /// them later is skipped (see <see cref="TakeRan"/>).
        /// </summary>
        public static void RunPrepared(EngineInstance instance, IDocument document, List<IHtmlScriptElement> scripts)
        {
            foreach (var script in scripts)
            {
                if (script.IsScriptStarted() && CanRunNow(script, document))
                {
                    Ran.Remove(script);
                    Ran.Add(script, null);

                    try
                    {
                        instance.RunScript(script.Text, script.Type, script.BaseUri, default);
                    }
                    catch (JavaScriptException error)
                    {
                        instance.ReportError(error);
                    }
                }
            }
        }

        /// <summary>
        /// Gets if the script already ran when it was inserted, which it then does not again.
        /// </summary>
        public static Boolean TakeRan(IElement element) =>
            element is IHtmlScriptElement script && Ran.Remove(script);

        private static void Add(Object candidate, ref Search search)
        {
            if (candidate is IHtmlScriptElement script)
            {
                search.Add(script);
            }
            else if (candidate is IDocumentFragment fragment && !(fragment is IShadowRoot))
            {
                //  the children of a fragment are what is inserted
                foreach (var child in fragment.ChildNodes)
                {
                    if (child is IHtmlScriptElement childScript)
                    {
                        search.Add(childScript);
                    }
                    else if (child is IElement element && search.IsIntoDocument)
                    {
                        AddDescendants(element, ref search);
                    }
                }
            }
            else if (candidate is IElement element && search.IsIntoDocument && !element.IsConnected())
            {
                AddDescendants(element, ref search);
            }
        }

        //  AngleSharp starts the scripts of a subtree once it gets into the document, so those
        //  nested in an element inserted there run before the insertion returns as well. Walking
        //  every subtree a call is given would make any call taking an element (e.g. contains)
        //  cost as much as its subtree, so it is only done for one going into the document.
        private static void AddDescendants(IElement root, ref Search search)
        {
            var pending = new Stack<INode>();
            pending.Push(root);

            while (pending.Count > 0)
            {
                var node = pending.Pop();

                if (node is IHtmlScriptElement script)
                {
                    search.Add(script);
                    continue;
                }

                var children = node.ChildNodes;

                //  pushed backwards, so that they are found in tree order, as AngleSharp runs them
                for (var i = children.Length - 1; i >= 0; i--)
                {
                    if (children[i] is IElement child)
                    {
                        pending.Push(child);
                    }
                }
            }
        }

        /// <summary>
        /// What is found for one call, and if what it gets is inserted into the document, which is
        /// only worked out when an element is given.
        /// </summary>
        private struct Search
        {
            private readonly Object _target;
            private Boolean? _isIntoDocument;

            public Search(Object target)
            {
                _target = target;
                _isIntoDocument = null;
                Found = null;

                //  A fragment is emptied by being inserted, i.e. as an argument. Looking through the
                //  one that is called would make filling or reading it quadratic to its children.
                if (target is IHtmlScriptElement script)
                {
                    Add(script);
                }
            }

            public List<IHtmlScriptElement> Found { get; private set; }

            public Boolean IsIntoDocument => _isIntoDocument ??= _target is INode node && node.IsConnected();

            public void Add(IHtmlScriptElement script)
            {
                if (!script.IsScriptStarted())
                {
                    (Found ??= new List<IHtmlScriptElement>()).Add(script);
                }
            }
        }

        //  a classic script with its text (not one to download, a module or an import map), in
        //  the document the engine runs, as AngleSharp runs it
        private static Boolean CanRunNow(IHtmlScriptElement script, IDocument document)
        {
            if (!ReferenceEquals(script.Owner, document) || script.HasAttribute(AttributeNames.Src) || String.IsNullOrEmpty(script.Text))
            {
                return false;
            }

            if (script.HasAttribute(AttributeNames.Event) && script.HasAttribute(AttributeNames.For))
            {
                return false;
            }

            var type = script.Type;

            if (String.IsNullOrEmpty(type))
            {
                var language = script.GetAttribute(AttributeNames.Language);
                return String.IsNullOrEmpty(language) || MimeTypeNames.IsJavaScript("text/" + language);
            }

            return MimeTypeNames.IsJavaScript(type);
        }
    }
}
