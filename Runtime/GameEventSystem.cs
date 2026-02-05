#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Neonalig.Core;
using UnityEngine;
using UnityEngine.Serialization;
using Debug = UnityEngine.Debug;

namespace Neonalig.GameEvents
{
	/// <summary> Global message bus for sending events between systems. </summary>
	/// <remarks> You may wish to use the <c>GameEventViewer</c> tool (Neonalig > View > Game Events) to see what events are being sent in real-time within the Unity Editor. </remarks>
	public sealed class GameEventSystem : SingletonMB<GameEventSystem>
	{
		private static event Action? _onInitializedBuffered;
		/// <summary> Event that is called when the event system is initialized. </summary>
		/// <remarks> If the system is already initialized, this event is called immediately. </remarks>
		public static event Action? OnInitialized
		{
			add
			{
				if (HasInstance)
					value?.Invoke();
				else
					_onInitializedBuffered += value;
			}
			remove => _onInitializedBuffered -= value;
		}

		protected override void OnAwake()
		{
			base.OnAwake();
			if (_onInitializedBuffered != null)
			{
				_onInitializedBuffered.Invoke();
				_onInitializedBuffered = null;
			}
		}

		#region Event Queue

		private readonly Dictionary<Type, EventQueue> _queues = new();

		private abstract class EventQueue
		{
            /// <summary>
            /// Invoke all listeners for this event type, using a dynamically-typed event object.
            /// </summary>
            /// <param name="eventObj"> The event object to pass to the listeners. </param>
            /// <param name="eventType"> The type of the eventObj. </param>
			public abstract void InvokeDynamic(object eventObj, Type eventType);

            /// <summary>
            /// Get all listeners for this event type.
            /// </summary>
            /// <returns>An array of listeners for this event type.</returns>
			public abstract Delegate[] GetListeners();

			/// <summary>
			/// Remove any listeners whose targets have been destroyed.
			/// </summary>
			/// <returns>The number of listeners that were cleaned up.</returns>
			public abstract int CleanupDestroyedListeners();
		}

		private sealed class EventQueue<T> : EventQueue where T : GameEvent
		{
			private event EventListener<T>? _csEvent;

			/// <summary> Add a listener to this event type </summary>
			/// <param name="listener"> The listener to add </param>
			public void AddListener(in EventListener<T> listener)
				=> _csEvent += listener;

			/// <summary> Remove a listener from this event type </summary>
			/// <param name="listener"> The listener to remove </param>
			public void RemoveListener(in EventListener<T> listener)
				=> _csEvent -= listener;

			/// <summary> Invoke all listeners </summary>
			/// <param name="eventObj"> The argument to pass to the listeners </param>
			public void Invoke(in T eventObj)
			{
				HasFiredAtLeastOnce = true;
				bool hadExceptionFromDestroyedObject = false;

				// Instead, call each listener directly, so we can capture exceptions and log them
				if (_csEvent?.GetInvocationList() is { Length: > 0 } invocationList)
				{
					int ln = invocationList.Length;
					// Debug.Log($"[{nameof(GameEventSystem)}] Invoking {ln} listeners for event {typeof(T)}\n" +
					//           $"Event data: {eventObj}\n" +
					//           $"Listeners: {string.Join(", ", Array.ConvertAll(invocationList, l => l.Method.Name))}");
					for (int i = 0; i < ln; i++)
					{
						Delegate listener = invocationList[i];
						try
						{
							((EventListener<T>)listener)(eventObj);
						}
						catch (Exception e)
						{
							Debug.LogError($"[{nameof(GameEventSystem)}] Exception while invoking event listener {i + 1}/{ln} ({listener.Method.Name}) for event {typeof(T)}. Individual listener will be skipped (but invocation will continue for the remaining listeners.) See below log for more details.");
							Debug.LogException(e);

							// Check if this exception might be from a destroyed Unity object
							if (IsListenerTargetDestroyed(listener))
							{
                                // Debug.LogWarning($"[{nameof(GameEventSystem)}] Detected that the listener target for method {listener.Method.Name} has been destroyed. This likely means that the object forgot to unsubscribe from the event in OnDestroy/OnDisable. The listener will be removed during the next cleanup pass.", listener.Target as UnityEngine.Object);
								hadExceptionFromDestroyedObject = true;
							}
                            // else
                            // {
                            //     Debug.LogWarning($"[{nameof(GameEventSystem)}] The listener target for method {listener.Method.Name} appears to be valid. The exception was likely caused by a bug in the listener code itself, and not because the object was destroyed. Please investigate the exception above.", listener.Target as UnityEngine.Object);
                            // }
						}
					}
				}

				// If we had exceptions from destroyed objects, trigger immediate cleanup
				if (hadExceptionFromDestroyedObject)
				{
                    if (HasInstance)
                    {
                        // Debug.Log($"[{nameof(GameEventSystem)}] Triggering immediate cleanup of destroyed listeners due to exceptions from destroyed objects.");
                        Instance.PerformCleanup(true);
                    }
                    else
                    {
                        // This should never happen, but just in case
                        Debug.LogWarning($"[{nameof(GameEventSystem)}] Cannot perform immediate cleanup of destroyed listeners because the GameEventSystem instance does not exist.");
                    }
				}
			}

			/// <summary>
			/// Check if a listener's target has been destroyed using multiple strategies.
			/// </summary>
			private static bool IsListenerTargetDestroyed(Delegate listener)
			{
				if (listener.Target == null)
					return false; // Static method or already null

				// Strategy 1: Try the Unity Object check with explicit type checking
				if (listener.Target is UnityEngine.Object obj)
				{
                    try
                    {
                        return obj == null; // Unity overrides the == operator to return true if the object was destroyed
                    }
                    catch
                    {
                        return true; // If accessing the object throws, consider it destroyed
                    }
				}

				// Strategy 2: For MonoBehaviour/Behaviour/Component specifically, check if gameObject is null
				if (listener.Target is Component cmp)
				{
					try
					{
						return cmp == null || cmp.gameObject == null;
					}
					catch
					{
						return true;
					}
				}

				return false;
			}

			/// <summary> Invoke all listeners </summary>
			/// <param name="eventObj"> The argument to pass to the listeners </param>
			/// <param name="eventType"> The type of the eventObj </param>
			public override void InvokeDynamic(object eventObj, Type eventType)
			{
				if (eventObj is T typedEventObj)
				{
					Invoke(typedEventObj);
				}
				else
				{
					Debug.LogError($"[{nameof(GameEventSystem)}] Trying to send event '{eventType}' with wrong type");
				}
			}

			/// <summary>
			/// Get all listeners for this event type.
			/// </summary>
			/// <returns> An array of listeners for this event type. </returns>
			public override Delegate[] GetListeners()
			{
				return _csEvent?.GetInvocationList() ?? Array.Empty<Delegate>();
			}

			/// <summary>
			/// Whether this event has ever been fired at least once.
			/// </summary>
			public bool HasFiredAtLeastOnce { get; private set; }

			/// <summary>
			/// Remove any listeners whose targets have been destroyed.
			/// </summary>
			/// <returns>The number of listeners that were cleaned up.</returns>
			public override int CleanupDestroyedListeners()
			{
				if (_csEvent == null)
					return 0;

				var invocationList = _csEvent.GetInvocationList();
				int cleanedCount = 0;
				EventListener<T>? newEvent = null;

				foreach (Delegate listener in invocationList)
				{
					if (IsListenerTargetDestroyed(listener))
					{
						cleanedCount++;
					}
					else
					{
						// Keep this listener - add it to the new event
						newEvent += (EventListener<T>)listener;
					}
				}

                if (cleanedCount == 0)
                    return 0; // No changes needed

                // Replace the old event with the cleaned one
                // This is required as we cannot remove from a multicast delegate reliably, since the casting to EventListener<T> results in a new delegate instance
				_csEvent = newEvent;

				return cleanedCount;
			}
		}

		#endregion

		/// <summary>
		/// Raised when an event is sent, and there is at least one listener for it.
		/// </summary>
		/// <seealso cref="OnUnhandledEventSent"/>
		/// <seealso cref="OnWeakEventSent"/>
		public event Action<GameEvent>? OnEventSent;

		/// <summary>
		/// Raised when an event is sent, but there are no listeners for it.
		/// </summary>
		/// <remarks> In release mode, no further operations are performed beyond raising this event and exiting prematurely. </remarks>
		/// <seealso cref="OnEventSent"/>
		/// <seealso cref="OnUnhandledWeakEventSent"/>
		public event Action<GameEvent>? OnUnhandledEventSent;

		/// <summary>
		/// Raised when an untyped event is sent (i.e. using <see cref="SendEventWeak(object,System.Type)"/> such as when an event is synced over the network), and there is at least one listener for it.
		/// </summary>
		/// <seealso cref="OnUnhandledWeakEventSent"/>
		/// <seealso cref="OnEventSent"/>
		public event Action<object>? OnWeakEventSent;

		/// <summary>
		/// Raised when an untyped event is sent (i.e. using <see cref="SendEventWeak(object,System.Type)"/> such as when an event is synced over the network), but there are no listeners for it.
		/// </summary>
		/// <remarks> In release mode, no further operations are performed beyond raising this event and exiting prematurely. </remarks>
		/// <seealso cref="OnWeakEventSent"/>
		/// <seealso cref="OnUnhandledEventSent"/>
		public event Action<object>? OnUnhandledWeakEventSent;

		/// <summary>
		/// Signature for an event listener that can be used to subscribe to events.
		/// </summary>
		/// <typeparam name="T"> The type of event to listen for. Must implement <see cref="GameEvent"/>. </typeparam>
		public delegate void EventListener<in T>(T e) where T : GameEvent;

		/// <summary> Send an event to all registered listeners of this event type. </summary>
		/// <typeparam name="T"> The type of event to send. </typeparam>
		/// <param name="eventObj"> The event to send. </param>
		/// <seealso cref="SendEventWeak(object,Type)"/>
		public static void SendEvent<T>(T eventObj) where T : GameEvent
		{
			// Ignoring events that are sent before the system is initialized or after it was already shutdown
			if (!HasInstance)
			{
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to send event before the event system was initialized, for event '{typeof(T)}'");
				return;
			}

			Instance.SendEvent_Internal(eventObj);
		}

		/// <inheritdoc cref="SendEventWeak(object,System.Type)"/>
		/// <seealso cref="SendEvent{T}"/>
		/// <seealso cref="SendEventWeak(object,Type)"/>
		[Obsolete("Events must be strongly-typed when being sent. Use SendEvent<T>(T) instead, or SendEventWeak(object, Type) if you need to send an event of a non-compile-time-known type.", true)]
		public static void SendEvent(GameEvent eventObj) => SendEventWeak(eventObj, eventObj.GetType());

		/// <summary> Send an event to all registered listeners of a non-compile-time-known event type. </summary>
		/// <remarks> Where possible, prefer <see cref="SendEvent{T}(T)"/>. </remarks>
		/// <param name="eventObj"> The event to send. </param>
		/// <param name="eventType"> The type of event to send. Must be a subtype of <see cref="GameEvent"/>. </param>
		/// <seealso cref="SendEvent{T}"/>
		public static void SendEventWeak(object eventObj, Type eventType)
		{
			// Ignoring events that are sent before the system is initialized or after it was already shutdown
			if (!HasInstance)
			{
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to send event before the event system was initialized, for event '{eventType}'");
				return;
			}

			Instance.SendEventWeak_Internal(eventObj, eventType);
		}

		/// <inheritdoc cref="SendEventWeak(object,Type)"/>
		public static void SendEventWeak(GameEvent eventObj) => SendEventWeak(eventObj, eventObj.GetType());

		/// <summary> Subscribe to an event. </summary>
		/// <remarks> This is generally done in OnEnable. </remarks>
		/// <typeparam name="T"> The type of event to subscribe to. </typeparam>
		/// <param name="callback"> [in] The callback to invoke when the event is sent. </param>
		public static void SubscribeToEvent<T>(in EventListener<T> callback) where T : GameEvent
		{
			if (!HasInstance)
			{
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to subscribe event listener before the event system was initialized, for event '{typeof(T)}'");
				return;
			}

			Instance.SubscribeToEvent_Internal(callback);
		}

		/// <summary>
		/// Subscribe to an event, but only invoke the callback once.<br/>
		/// Once raised, the callback will be automatically unsubscribed.
		/// </summary>
		/// <param name="callback"> The callback to invoke when the event is sent. </param>
		/// <typeparam name="T"> The type of event to subscribe to. </typeparam>
		public static void SubscribeOneShotToEvent<T>(EventListener<T> callback) where T : GameEvent
		{
			SubscribeToEvent<T>(OneShotCallback);
			return;

			void OneShotCallback(T e)
			{
				UnsubscribeFromEvent<T>(OneShotCallback);
				callback(e);
			}
		}

		/// <summary> Unsubscribe from an event. </summary>
		/// <remarks> This is generally done in OnDisable. </remarks>
		/// <typeparam name="T"> The type of event to unsubscribe from. </typeparam>
		/// <param name="callback"> [in] The callback to remove. </param>
		public static void UnsubscribeFromEvent<T>(in EventListener<T> callback) where T : GameEvent
		{
			// This can happen when the game is ended/closed and the game event system was destroyed before everything else
			if (!HasInstance)
				return;

			Instance.UnsubscribeFromEvent_Internal(callback);
		}

		/// <summary>
		/// Check if an event of the given type has ever been fired at least once.
		/// </summary>
		/// <typeparam name="T"> The type of event to check. </typeparam>
		/// <returns> True if the event has been fired at least once, false otherwise. </returns>
		public static bool HasEventFiredAtLeastOnce<T>() where T : GameEvent
		{
			if (!HasInstance)
				return false;

			if (Instance._queues.TryGetValue(typeof(T), out EventQueue queue) && queue is EventQueue<T> typedQueue)
			{
				return typedQueue.HasFiredAtLeastOnce;
			}

			return false;
		}

		#region Implementations

		/// <inheritdoc cref="SendEvent{T}(T)"/>
		private void SendEvent_Internal<T>(T eventObj) where T : GameEvent
		{
			Type eventType = typeof(T);
			if (!_queues.TryGetValue(eventType, out EventQueue queue))
			{
				OnUnhandledEventSent?.Invoke(eventObj);
				return;
			}

			if (queue is EventQueue<T> typedQueue)
			{
				OnEventSent?.Invoke(eventObj);
				typedQueue.Invoke(eventObj);
			}
			else
			{
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to send event '{eventType}' with wrong type {queue.GetType()} (expected {typeof(EventQueue<T>)}).");
			}
		}

		/// <inheritdoc cref="SendEventWeak(object,System.Type)"/>
		private void SendEventWeak_Internal(object eventObj, Type eventType)
		{
			if (!_queues.TryGetValue(eventType, out EventQueue queue))
			{
				OnUnhandledWeakEventSent?.Invoke(eventObj);
				return;
			}

			OnWeakEventSent?.Invoke(eventObj);
			queue.InvokeDynamic(eventObj, eventType);
		}

		/// <inheritdoc cref="SubscribeToEvent{T}"/>
		private void SubscribeToEvent_Internal<T>(in EventListener<T> callback) where T : GameEvent
		{
			Type eventType = typeof(T);
			if (!_queues.TryGetValue(eventType, out EventQueue queue))
			{
				queue = new EventQueue<T>();
				_queues.Add(eventType, queue);
			}

			if (queue is EventQueue<T> typedQueue)
			{
				typedQueue.AddListener(callback);
			}
			else
			{
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to subscribe event '{eventType}' with wrong type");
			}
		}

		/// <inheritdoc cref="UnsubscribeFromEvent{T}"/>
		private void UnsubscribeFromEvent_Internal<T>(in EventListener<T> callback) where T : GameEvent
		{
			Type eventType = typeof(T);
			if (!_queues.TryGetValue(eventType, out EventQueue queue))
			{
				return;
			}

			if (queue is EventQueue<T> typedQueue)
			{
				typedQueue.RemoveListener(callback);
			}
			else
			{
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to unsubscribe event '{eventType}' with wrong type");
			}
		}

		/// <summary>
		/// Get all listeners for a given event type.
		/// </summary>
		/// <remarks> This is mainly used for debugging purposes. </remarks>
		/// <param name="eventType"> The type of event to get listeners for. </param>
		/// <returns> An array of listeners for the given event type. </returns>
		public Delegate[] Internal_GetListeners(Type eventType)
		{
			return _queues.TryGetValue(eventType, out EventQueue queue)
				? queue.GetListeners()
				: Array.Empty<Delegate>();
		}

		/// <summary>
		/// Get all listeners for a given event.
		/// </summary>
		/// <remarks> This is mainly used for debugging purposes. This overload is equivalent to calling <see cref="Internal_GetListeners(Type)"/> with <c>eventObj.GetType()</c>. </remarks>
		/// <param name="eventObj"> The event to get listeners for. </param>
		/// <returns> An array of listeners for the given event. </returns>
		public Delegate[] Internal_GetListeners(GameEvent eventObj)
			=> Internal_GetListeners(eventObj.GetType());

		#endregion

        [FormerlySerializedAs("cleanupInterval")]
        [Tooltip(
            "How often to check for and cleanup destroyed listeners (in seconds).\n" +
            "Cleanup also happens when exceptions are thrown from destroyed objects.\n" +
            "Set to 0 or negative to disable automatic cleanup."
        )]
        [SerializeField] private float _cleanupInterval = 30f;

        [FormerlySerializedAs("logCleanupWarnings")]
        [Tooltip(
            "Whether to log warnings when cleaning up destroyed listeners.\n" +
            "This can help identify objects that forgot to unsubscribe from events in OnDestroy/OnDisable."
        )]
        [SerializeField] private bool _logCleanupWarnings = true;

        private float _timeUntilNextCleanup = 0f;
        private void LateUpdate()
        {
            if (_cleanupInterval <= 0f) return;

            if (_timeUntilNextCleanup <= 0f)
            {
                PerformCleanup(false);
                _timeUntilNextCleanup = _cleanupInterval;
            }
            else
            {
                _timeUntilNextCleanup -= Time.unscaledDeltaTime;
            }
        }

        /// <summary>
		/// Perform the actual cleanup operation.
		/// </summary>
		/// <param name="isImmediateCleanup">Whether this is an immediate cleanup triggered by exceptions.</param>
		/// <returns>The total number of listeners cleaned up.</returns>
		private int PerformCleanup(bool isImmediateCleanup)
		{
			int totalCleaned = 0;

			foreach (var pair in _queues)
			{
				int cleaned = pair.Value.CleanupDestroyedListeners();
				if (cleaned > 0)
				{
					totalCleaned += cleaned;

					if (_logCleanupWarnings)
					{
						string cleanupType = isImmediateCleanup ? "Exception-triggered" : "Periodic";
						Debug.LogWarning($"[{nameof(GameEventSystem)}] {cleanupType} cleanup: removed {cleaned} destroyed event listener(s) for event type '{pair.Key.Name}'.\n" +
                                         "This indicates that some objects forgot to unsubscribe from events in OnDestroy/OnDisable.");
					}
				}
			}

			return totalCleaned;
		}

        [ContextMenu("Cleanup Destroyed Listeners Now")]
        private void Editor_CleanupDestroyedListenersNow()
        {
            CleanupDestroyedListenersNow_Internal();
        }

		/// <summary>
		/// Manually trigger cleanup of destroyed listeners for all event types.
		/// </summary>
		/// <returns>The total number of listeners that were cleaned up.</returns>
		public static int CleanupDestroyedListenersNow()
		{
			if (!HasInstance)
				return 0;

			return Instance.CleanupDestroyedListenersNow_Internal();
		}

        /// <summary>
		/// Manually trigger cleanup of destroyed listeners for all event types.
		/// </summary>
		/// <returns>The total number of listeners that were cleaned up.</returns>
		private int CleanupDestroyedListenersNow_Internal()
		{
			// Use the centralized cleanup method, but mark it as manual (not exception-triggered)
			int totalCleaned = PerformCleanup(false);

            if (_logCleanupWarnings)
            {
                if (totalCleaned > 0)
                {
                    Debug.LogWarning($"[{nameof(GameEventSystem)}] Manual cleanup completed: removed {totalCleaned} destroyed listener(s).");
                }
                else
                {
                    Debug.Log($"[{nameof(GameEventSystem)}] Manual cleanup completed: no destroyed listeners found.");
                }
            }

			return totalCleaned;
		}
	}

	/// <summary>
	/// Wait for a specific event to be sent before continuing execution in a coroutine.
	/// </summary>
	/// <typeparam name="T"> The type of event to wait for. Must implement <see cref="GameEvent"/>. </typeparam>
	/// <seealso cref="WaitForEventIfNotYetFired{T}"/>
	public sealed class WaitForEvent<T> : CustomYieldInstruction where T : GameEvent
	{
		private readonly Func<T, bool>? _condition;
		private bool _conditionMet = false;

		public T? Event { get; private set; }

		public WaitForEvent(Func<T, bool>? condition = null)
		{
			this._condition = condition;
			GameEventSystem.SubscribeToEvent<T>(OnEventReceived);
		}

		public override bool keepWaiting
		{
			get
			{
				if (_conditionMet)
				{
					GameEventSystem.UnsubscribeFromEvent<T>(OnEventReceived);
					return false;
				}
				return true;
			}
		}

		private void OnEventReceived(T e)
		{
			if (_condition == null || _condition(e))
			{
				_conditionMet = true;
				Event = e;
				GameEventSystem.UnsubscribeFromEvent<T>(OnEventReceived);
			}
		}
	}

    /// <summary>
    /// Wait for a specific event to be sent before continuing execution in a coroutine, but only if it hasn't already been sent at least once.
    /// </summary>
    /// <remarks> If the event has already been sent at least once, the wait will complete immediately. </remarks>
    /// <typeparam name="T"> The type of event to wait for. Must implement <see cref="GameEvent"/>. </typeparam>
    /// <seealso cref="WaitForEvent{T}"/>
    /// <seealso cref="GameEventSystem.HasEventFiredAtLeastOnce{T}"/>
    public sealed class WaitForEventIfNotYetFired<T> : CustomYieldInstruction where T : GameEvent
    {
        private bool _eventFired = false;

        public T? Event { get; private set; }

        public WaitForEventIfNotYetFired()
        {
            if (GameEventSystem.HasEventFiredAtLeastOnce<T>())
                _eventFired = true;
            else
                GameEventSystem.SubscribeOneShotToEvent<T>(OnEventReceived);
        }

        // ReSharper disable once ConvertToAutoPropertyWithPrivateSetter // Justification: False positive. Modification cannot be made as that would introduce a setter to an overridden member, which is not allowed.
        public override bool keepWaiting => !_eventFired;

        private void OnEventReceived(T e)
        {
            _eventFired = true;
            Event = e;
        }
    }
}
