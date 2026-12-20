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
            var found = default(List<IHtmlScriptElement>);
            AddTarget(target, ref found);
            AddArguments(arguments, 0, ref found);
            return found;
        }

        /// <summary>
        /// Finds the scripts a call of an extension method may insert, whose target is the first
        /// of the arguments.
        /// </summary>
        public static List<IHtmlScriptElement> FindUnstarted(Object[] arguments)
        {
            var found = default(List<IHtmlScriptElement>);

            if (arguments.Length > 0)
            {
                AddTarget(arguments[0], ref found);
                AddArguments(arguments, 1, ref found);
            }

            return found;
        }

        private static void AddArguments(Object[] arguments, Int32 start, ref List<IHtmlScriptElement> found)
        {
            for (var i = start; i < arguments.Length; i++)
            {
                var argument = arguments[i];

                if (argument is Array items)
                {
                    foreach (var item in items)
                    {
                        Add(item, ref found);
                    }
                }
                else
                {
                    Add(argument, ref found);
                }
            }
        }

        //  A fragment is emptied by being inserted, i.e. as an argument. Looking through the one
        //  that is called would make filling or reading it quadratic to the number of its children.
        private static void AddTarget(Object target, ref List<IHtmlScriptElement> found)
        {
            if (target is IHtmlScriptElement)
            {
                Add(target, ref found);
            }
        }

        /// <summary>
        /// Finds the scripts a call of a registered member may insert, from the arguments as
        /// script passed them: what is inserted is a node, so it arrives as its proxy and needs
        /// no conversion to be found.
        /// </summary>
        public static List<IHtmlScriptElement> FindUnstarted(Object target, JsValue[] arguments)
        {
            var found = default(List<IHtmlScriptElement>);
            AddTarget(target, ref found);

            for (var i = 0; i < arguments.Length; i++)
            {
                if (arguments[i] is IDomProxy proxy)
                {
                    Add(proxy.Value, ref found);
                }
            }

            return found;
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

        private static void Add(Object candidate, ref List<IHtmlScriptElement> found)
        {
            if (candidate is IHtmlScriptElement script && !script.IsScriptStarted())
            {
                (found ??= new List<IHtmlScriptElement>()).Add(script);
            }
            else if (candidate is IDocumentFragment fragment)
            {
                //  the children of a fragment are what is inserted
                foreach (var child in fragment.ChildNodes)
                {
                    Add(child, ref found);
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
