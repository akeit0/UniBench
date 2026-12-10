using System;
using System.Threading;
using UnityEngine;

namespace UniBench
{
    // Records the first exception that Unity logs while a frame or operation case runs. Unity logs an
    // exception thrown from Update, a coroutine or a job and keeps running, so without this a case could
    // finish with less work than it intended and still pass validation.
    internal sealed class ExceptionWatch : IDisposable
    {
        private string first;

        internal ExceptionWatch() => Application.logMessageReceivedThreaded += OnLog;

        // The first logged exception, or null.
        internal string Failure => Volatile.Read(ref first);

        private void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type == LogType.Exception)
                Interlocked.CompareExchange(ref first, condition, null);
        }

        public void Dispose() => Application.logMessageReceivedThreaded -= OnLog;
    }
}
