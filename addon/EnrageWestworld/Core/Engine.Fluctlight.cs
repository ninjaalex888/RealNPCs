// [Mind] FluctlightMemory (off as it comes): the engine's side of the FluctlightDB archive (Core/FluctlightMemory.cs). With it off
// this file does nothing: no link, no thread, no change to any request. Plain C#, no game.
using System;

namespace EnrageWestworld.Core
{
    public partial class Engine
    {
        private FluctlightLink _fluct;
        private string _fluctUrl;
        private bool _fluctTold;

        /// The archive link while [Mind] FluctlightMemory is on and its address is one on this PC, else null. Made when first
        /// wanted (and again if the address changes in the settings panel); a link nobody asks for ends its own thread.
        public FluctlightLink Fluct
        {
            get
            {
                if (Cfg == null || !Cfg.FluctlightMemory)
                    return null;
                string url = Cfg.FluctlightUrl;
                if (_fluct != null && _fluctUrl == url)
                    return _fluct;
                if (!FluctlightMemory.IsLocal(url))
                {
                    if (!_fluctTold)
                        Log?.Invoke("FluctlightDB memory: " + url + " isn't an address on this PC (http://127.0.0.1:port); the archive stays off.");
                    _fluctTold = true;
                    return null;
                }
                _fluctUrl = url;
                _fluct = new FluctlightLink(url, Log);
                Log?.Invoke("FluctlightDB memory: on, archive bridge at " + url + " (people's memories are kept there too; looked up for the AI model's thoughts).");
                return _fluct;
            }
        }

        /// Called as a thought's request is made: queues new memories for the archive, and puts in the one memory from it that
        /// fits the moment (if an earlier look has come back). Never blocks; with the setting off, nothing.
        private void FluctlightFill(LanguageRequest r, Person p, PersonState st)
        {
            FluctlightLink link = Fluct;
            if (link == null || r == null || p == null || p.Id == null)
                return;
            try
            {
                int ms = Environment.TickCount;
                link.Pulse(Store, ms);
                link.Enrich(r, p.Id, st, ms, Store.LastGameMin);
            }
            catch (Exception ex)
            {
                Log?.Invoke("FluctlightDB memory: " + ex.GetType().Name + " (skipped this thought's lookup).");   // the game goes on without it
            }
        }

        /// For F7 and the log: how the archive is doing, or null when it's off.
        public string FluctStatus()
        {
            return Cfg != null && Cfg.FluctlightMemory && _fluct != null ? _fluct.Status() : null;
        }
    }
}
