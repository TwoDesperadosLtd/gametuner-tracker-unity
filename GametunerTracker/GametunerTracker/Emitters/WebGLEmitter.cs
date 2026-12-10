/*
 * WebGLEmitter.cs
 * GametunerTracker.Emitters
 *
 * This program is licensed to you under the Apache License Version 2.0,
 * and you may not use this file except in compliance with the Apache License Version 2.0.
 * You may obtain a copy of the Apache License Version 2.0 at http://www.apache.org/licenses/LICENSE-2.0.
 *
 * Unless required by applicable law or agreed to in writing,
 * software distributed under the Apache License Version 2.0 is distributed on an
 * "AS IS" BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the Apache License Version 2.0 for the specific language governing permissions and limitations there under.
 *
 * License: Apache License Version 2.0
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using GametunerTracker.Enums;
using GametunerTracker.Logging;
using GametunerTracker.Payloads;
using GametunerTracker.Storage;
using UnityEngine;
using UnityEngine.Networking;

namespace GametunerTracker.Emitters
{
    /// <summary>
    /// Emitter for WebGL builds. Browsers have no threads and no HttpClient, so this emitter
    /// stores events on the calling (main) thread and sends them from a coroutine with UnityWebRequest.
    /// Work is spread over frames with yields so a large backlog doesn't cause a frame spike.
    /// </summary>
    internal class WebGLEmitter : AbstractEmitter
    {
        private const float POLL_INTERVAL_SECONDS = 1f;
        private const int REQUEST_TIMEOUT_SECONDS = 30;

        private bool sending = false;

        /// <summary>
        /// Initializes a new instance of the <see cref="GametunerTracker.Emitters.WebGLEmitter"/> class.
        /// </summary>
        /// <param name="endpoint">The collector endpoint uri</param>
        /// <param name="protocol">What protocol to send under</param>
        /// <param name="method">Only POST is supported; GET falls back to POST</param>
        /// <param name="sendLimit">The amount of events to pull from the database per sending attempt</param>
        /// <param name="byteLimitGet">The byte limit for a GET request</param>
        /// <param name="byteLimitPost">The byte limit for a POST request</param>
        /// <param name="eventStore">Will default to new EventStore()</param>
        public WebGLEmitter(string endpoint, HttpProtocol protocol = HttpProtocol.HTTPS, HttpMethod method = HttpMethod.POST,
                            int sendLimit = 25, long byteLimitGet = 52000, long byteLimitPost = 52000, IStore eventStore = null)
        {
            Utils.CheckArgument(!String.IsNullOrEmpty(endpoint), "Endpoint cannot be null or empty.");
            if (method != HttpMethod.POST)
            {
                Log.Debug("WebGLEmitter: only POST is supported, using POST.");
                method = HttpMethod.POST;
            }
            this.endpoint = endpoint;
            this.httpProtocol = protocol;
            this.httpMethod = method;
            this.collectorUri = MakeCollectorUri(endpoint, protocol, method);
            this.sendLimit = sendLimit;
            this.byteLimitGet = byteLimitGet;
            this.byteLimitPost = byteLimitPost;
            this.eventStore = eventStore ?? new EventStore();
        }

        /// <summary>
        /// Adds an event payload to the database.
        /// </summary>
        /// <param name="payload">Payload.</param>
        public override void Add(TrackerPayload payload)
        {
            try
            {
                eventStore.AddEvent(payload);
            }
            catch (Exception e)
            {
                Log.Error("WebGLEmitter: failed to store event: " + e.Message);
            }
        }

        /// <summary>
        /// Starts the emit loop coroutine on the main thread.
        /// </summary>
        public override void Start()
        {
            if (sending)
            {
                return;
            }
            sending = true;
            UnityMainThreadDispatcher.Instance.Enqueue(EmitLoop());
        }

        /// <summary>
        /// Stops the emit loop; it exits at its next step.
        /// </summary>
        public override void Stop()
        {
            sending = false;
        }

        /// <summary>
        /// Gets whether the emitter is currently sending.
        /// </summary>
        public override bool IsSending()
        {
            return sending;
        }

        // --- Emit loop

        private IEnumerator EmitLoop()
        {
            Log.Debug("WebGLEmitter: EmitLoop starting up");

            while (sending)
            {
                if (SafeEventCount() == 0)
                {
                    yield return new WaitForSecondsRealtime(POLL_INTERVAL_SECONDS);
                    continue;
                }

                List<EventRow> events = SafeGetEvents();
                yield return null;

                if (events == null || events.Count == 0)
                {
                    Log.Debug("WebGLEmitter: No valid events to send; waiting for userID...");
                    yield return new WaitForSecondsRealtime(FAIL_VALIDATION_INTERVAL / 1000f);
                    continue;
                }

                List<PostBatch> batches = SafeBuildBatches(events);
                if (batches.Count == 0)
                {
                    yield return new WaitForSecondsRealtime(FAIL_INTERVAL / 1000f);
                    continue;
                }
                yield return null;

                int success = 0;
                int failure = 0;
                List<Guid> eventsToDelete = new List<Guid>();

                foreach (PostBatch batch in batches)
                {
                    if (!sending)
                    {
                        break;
                    }

                    using (UnityWebRequest request = CreateRequest(batch.Body))
                    {
                        yield return request.SendWebRequest();

                        bool ok = batch.Oversize || IsSuccess(request);
                        if (ok)
                        {
                            eventsToDelete.AddRange(batch.RowIds);
                            success += batch.RowIds.Count;
                        }
                        else
                        {
                            failure += batch.RowIds.Count;
                            Log.Debug("WebGLEmitter: request failed: " + request.responseCode + " " + request.error);
                        }
                    }
                }

                if (eventsToDelete.Count > 0)
                {
                    SafeDeleteEvents(eventsToDelete);
                }

                Log.Debug("WebGLEmitter: event sending results.");
                Log.Debug(" + Successful: " + success);
                Log.Debug(" + Failure: " + failure);

                if (failure > 0 && success == 0)
                {
                    Log.Error(string.Format("WebGLEmitter: All events failed to send to address {0}. Pausing emitter for ten seconds...", collectorUri));
                    yield return new WaitForSecondsRealtime(FAIL_INTERVAL / 1000f);
                }
                else
                {
                    yield return null;
                }
            }

            Log.Debug("WebGLEmitter: EmitLoop shutting down...");
        }

        // --- Helpers (no yields, so they can catch exceptions and keep the coroutine alive)

        private UnityWebRequest CreateRequest(string body)
        {
            UnityWebRequest request = new UnityWebRequest(collectorUri, "POST");
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", Constants.POST_CONTENT_TYPE);
            request.timeout = REQUEST_TIMEOUT_SECONDS;
            return request;
        }

        private static bool IsSuccess(UnityWebRequest request)
        {
            return string.IsNullOrEmpty(request.error) && request.responseCode >= 200 && request.responseCode < 300;
        }

        private long SafeEventCount()
        {
            try
            {
                return eventStore.GetEventCount();
            }
            catch (Exception e)
            {
                Log.Error("WebGLEmitter: failed to read event count: " + e.Message);
                return 0;
            }
        }

        private List<EventRow> SafeGetEvents()
        {
            try
            {
                return AddBundleID(eventStore.GetEvents(sendLimit));
            }
            catch (Exception e)
            {
                Log.Error("WebGLEmitter: failed to read events: " + e.Message);
                return null;
            }
        }

        private List<PostBatch> SafeBuildBatches(List<EventRow> events)
        {
            try
            {
                return BuildPostBatches(events);
            }
            catch (Exception e)
            {
                Log.Error("WebGLEmitter: failed to build requests: " + e.Message);
                return new List<PostBatch>();
            }
        }

        private void SafeDeleteEvents(List<Guid> rowIds)
        {
            try
            {
                eventStore.DeleteEvents(rowIds);
            }
            catch (Exception e)
            {
                Log.Error("WebGLEmitter: failed to delete sent events: " + e.Message);
            }
        }
    }
}
