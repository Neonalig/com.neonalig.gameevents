using System.Diagnostics;
using UnityEngine;

namespace Neonalig.GameEvents
{
    /// <summary>
    /// Wait for a specific event to be sent before continuing execution in a coroutine, but only if it hasn't already been sent at least once.
    /// </summary>
    /// <remarks> If the event has already been sent at least once, the wait will complete immediately. </remarks>
    /// <typeparam name="T"> The type of event to wait for. Must implement <see cref="GameEvent"/>. </typeparam>
    /// <seealso cref="WaitForEvent{T}"/>
    /// <seealso cref="GameEventSystem.HasEventPublishedAtLeastOnce{T}"/>
    public sealed class WaitForEventIfNotYetPublished<T> : CustomYieldInstruction where T : GameEvent
    {
        private bool _eventPublished = false;

        /// <summary>
        /// The event instance that was received, if the event had not been published at least once before. If the event had already been published at least once, this will be null since the wait completes immediately without receiving a new event instance (and old events are not cached).
        /// </summary>
        public T? Event { get; private set; }

        public WaitForEventIfNotYetPublished()
        {
            if (GameEventSystem.HasEventPublishedAtLeastOnce<T>())
                _eventPublished = true;
            else
                GameEventSystem.SubscribeOneShot<T>(OnEventReceived);
        }

        // ReSharper disable once ConvertToAutoPropertyWithPrivateSetter // Justification: False positive. Modification cannot be made as that would introduce a setter to an overridden member, which is not allowed.
        public override bool keepWaiting => !_eventPublished;

        private void OnEventReceived(T e)
        {
            _eventPublished = true;
            Event = e;
        }
    }
}