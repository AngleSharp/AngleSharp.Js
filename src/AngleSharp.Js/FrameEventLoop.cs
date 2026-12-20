namespace AngleSharp.Js
{
    using AngleSharp.Browser;
    using AngleSharp.Common;
    using System;
    using System.Threading;

    /// <summary>
    /// The event loop of a frame, which is the one of its page: scripts of both reach into the DOM
    /// of each other, so their tasks have to run on the same thread. Only what belongs to the frame
    /// is cancelled with it, the loop goes on for the page.
    /// </summary>
    sealed class FrameEventLoop : IEventLoop
    {
        private readonly IEventLoop _parent;
        private readonly IBrowsingContext _context;
        private volatile Boolean _cancelled;

        public FrameEventLoop(IEventLoop parent, IBrowsingContext context)
        {
            _parent = parent;
            _context = context;
        }

        public ICancellable Enqueue(Action<CancellationToken> action, TaskPriority priority) => _parent.Enqueue(cancel =>
        {
            if (_cancelled)
            {
                return;
            }

            try
            {
                action.Invoke(cancel);
            }
            catch (Exception ex)
            {
                // reported where it happened instead of to the page
                _context.TrackError(ex);
            }
        }, priority);

        public void Spin() => _parent.Spin();

        public void CancelAll() => _cancelled = true;
    }
}
