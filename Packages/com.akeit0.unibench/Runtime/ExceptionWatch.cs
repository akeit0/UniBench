using System;
using System.Threading;
using UnityEngine;

namespace UniBench
{
    // Records the first exception that Unity logs while a benchmark case runs. Unity logs an
    // exception thrown from Update, a coroutine or a job and keeps running, so without this a case could
    // finish with less work than it intended and still pass validation.
    internal sealed class ExceptionWatch : IDisposable
    {
        private string first;

        internal ExceptionWatch() => Application.logMessageReceivedThreaded += OnLog;

        internal void Check(string caseId)
        {
            if (Volatile.Read(ref first) is string failure)
                throw new InvalidOperationException($"An exception was logged during {caseId}: {failure}");
        }

        private void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type == LogType.Exception)
                Interlocked.CompareExchange(ref first, condition, null);
        }

        public void Dispose() => Application.logMessageReceivedThreaded -= OnLog;
    }
}
