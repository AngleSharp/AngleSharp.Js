namespace AngleSharp.Js.Tests
{
    using Acornima;
    using AngleSharp.Dom;
    using AngleSharp.Html.Dom;
    using AngleSharp.Js.Cache;
    using NUnit.Framework;
    using System;
    using System.Threading.Tasks;

    /// <summary>
    /// What is kept for the whole process, or left out, to make documents and calls cheap.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class CachingTests
    {
        private static Object Prepare(String source) =>
            ScriptCache.GetOrCreate(source, null, default(Position), TimeSpan.FromSeconds(10)).Program;

        //  a script that is cheap to parse, but takes a 32nd of the capacity
        private static String CreateLargeScript(String name) =>
            $"var {name}; /*{new String('x', ScriptCache.Capacity / 32)}*/";

        [Test]
        public void AScriptIsStillCachedAfterManyOthers()
        {
            for (var i = 0; i < 100; i++)
            {
                Prepare($"var manyOthers{i}");
            }

            var source = "var afterManyOthers";

            Assert.AreSame(Prepare(source), Prepare(source));
        }

        [Test]
        public void TheScriptsInUseStayWhenTheCacheIsFull()
        {
            var used = CreateLargeScript("used");
            var unused = CreateLargeScript("unused");
            var usedProgram = Prepare(used);
            var unusedProgram = Prepare(unused);

            for (var i = 0; i < 64; i++)
            {
                Prepare(CreateLargeScript($"filler{i}"));
                Assert.AreSame(usedProgram, Prepare(used));
            }

            Assert.AreNotSame(unusedProgram, Prepare(unused));
        }

        [Test]
        public void AScriptLargerThanTheCacheIsCached()
        {
            var source = $"var larger; /*{new String('x', ScriptCache.Capacity + 1)}*/";

            Assert.AreSame(Prepare(source), Prepare(source));
        }

        [Test]
        public async Task ACalledFragmentIsNotSearchedForScripts()
        {
            var document = await BrowsingContext.New().OpenNewAsync();
            var fragment = document.CreateDocumentFragment();
            fragment.AppendChild(document.CreateElement("script"));

            Assert.IsNull(InsertedScripts.FindUnstarted(fragment, new Object[0]));
            Assert.IsNull(InsertedScripts.FindUnstarted(new Object[] { fragment }));
            Assert.AreEqual(1, InsertedScripts.FindUnstarted(document.Body, new Object[] { fragment }).Count);
            Assert.AreEqual(1, InsertedScripts.FindUnstarted(new Object[] { document.Body, fragment }).Count);
        }

        [Test]
        public async Task AScriptOfAnInsertedFragmentRunsBeforeTheInsertionReturns()
        {
            var result = await @"(function () {
                var order = [];
                window.ranInFragment = function () { order.push('script'); };
                var script = document.createElement('script');
                script.text = 'ranInFragment()';
                script.type = 'text/template';
                var fragment = document.createDocumentFragment();
                fragment.appendChild(script);
                script.type = '';
                order.push('filled');
                document.head.appendChild(fragment);
                order.push('inserted');
                return order.join();
            })()".EvalScriptAsync();

            Assert.AreEqual("filled,script,inserted", result);
        }

        //  AngleSharp 1.11.3 starts a script once it is in the document; the ones before as soon as
        //  it has a parent, and the scripts nested in an element are then run before it is inserted
        private static async Task AssumeScriptsStartInTheDocument()
        {
            var document = await BrowsingContext.New(Configuration.Default.WithJs()).OpenNewAsync();
            var script = document.CreateElement<IHtmlScriptElement>();
            script.Text = "//";
            document.CreateElement("div").AppendChild(script);

            if (script.IsScriptStarted())
            {
                Assert.Ignore("The version of AngleSharp starts a script that is not in the document.");
            }
        }

        private const String InsertionOrder = @"(function () {{
            var order = [];
            window.ran = function (name) {{ order.push(name); }};
            function script(name) {{ var s = document.createElement('script'); s.text = 'ran(""' + name + '"")'; return s; }}
            {0}
            order.push('inserted');
            return order.join();
        }})()";

        [TestCase("var d = document.createElement('div'); d.appendChild(script('a')); order.push('filled'); document.head.appendChild(d);", "filled,a,inserted")]
        [TestCase("var d = document.createElement('div'), e = document.createElement('p'); e.appendChild(script('a')); d.appendChild(e); d.appendChild(script('b')); order.push('filled'); document.head.appendChild(d);", "filled,a,b,inserted")]
        [TestCase("var f = document.createDocumentFragment(), d = document.createElement('div'); d.appendChild(script('a')); f.appendChild(d); f.appendChild(script('b')); order.push('filled'); document.head.appendChild(f);", "filled,a,b,inserted")]
        [TestCase("var d = document.createElement('div'); d.appendChild(script('a')); order.push('filled'); document.head.insertBefore(d, document.head.firstChild);", "filled,a,inserted")]
        [TestCase("var d = document.createElement('div'); d.appendChild(script('a')); order.push('filled'); document.head.append(d);", "filled,a,inserted")]
        [TestCase("var d = document.createElement('div'), e = document.createElement('div'); e.appendChild(script('a')); d.appendChild(e); order.push('filled');", "filled,inserted")]
        public async Task ANestedScriptRunsBeforeTheInsertionIntoTheDocumentReturns(String code, String expected)
        {
            await AssumeScriptsStartInTheDocument();

            var result = await String.Format(InsertionOrder, code).EvalScriptAsync();

            Assert.AreEqual(expected, result);
        }

        [Test]
        public async Task AnElementOutsideTheDocumentIsNotSearchedForScripts()
        {
            var document = await BrowsingContext.New().OpenNewAsync();
            var detached = document.CreateElement("div");
            var element = document.CreateElement("p");
            element.AppendChild(document.CreateElement("script"));

            Assert.IsNull(InsertedScripts.FindUnstarted(detached, new Object[] { element }));
            Assert.IsNull(InsertedScripts.FindUnstarted(document.Body, new Object[] { document.Body.ParentElement }));
            Assert.AreEqual(1, InsertedScripts.FindUnstarted(document.Body, new Object[] { element }).Count);
        }

        [Test]
        public async Task DocumentsOfOtherLibrariesDoNotShareWhatIsPublished()
        {
            if (RegisteredDomSetup.IsRegistered)
            {
                Assert.Ignore("The registration decides what is published.");
            }

            var html = "<!doctype html><script>document.title = typeof CSSStyleSheet</script>";

            for (var i = 0; i < 2; i++)
            {
                var plain = await BrowsingContext.New(Configuration.Default.WithJs()).OpenAsync(m => m.Content(html));
                var css = await BrowsingContext.New(Configuration.Default.WithCss().WithJs()).OpenAsync(m => m.Content(html));

                Assert.AreEqual("undefined", plain.Title);
                Assert.AreEqual("function", css.Title);
            }
        }
    }
}
