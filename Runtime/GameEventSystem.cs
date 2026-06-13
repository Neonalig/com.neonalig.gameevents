#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Neonalig.GameEvents
{
	/// <summary>Global message bus for sending events between systems.</summary>
	public static class GameEventSystem
	{
		private static event Action? _onInitializedBuffered;

		/// <summary>Called when the event system is initialised. If already initialised, invoked immediately.</summary>
		public static event Action? OnInitialized
		{
			add
			{
				EnsureInitialized();
				if (_initialized)
					value?.Invoke();
				else
					_onInitializedBuffered += value;
			}
			remove => _onInitializedBuffered -= value;
		}

        /// <summary>Event signature for when a strongly-typed event is sent and there is at least one listener for it.</summary>
        /// <typeparam name="T">The type of the event being published. Must implement <see cref="GameEvent"/>.</typeparam>
        /// <param name="e">The event instance being published.</param>
        public delegate void EventPublishedDelegate<in T>(T e) where T : GameEvent;

        /// <summary>Raised when a strongly-typed event is sent and there is at least one listener for it.</summary>
        public static event EventPublishedDelegate<GameEvent>? OnEventPublished;

        /// <summary>Raised when a strongly-typed event is sent but there are no listeners for it.</summary>
        public static event EventPublishedDelegate<GameEvent>? OnUnhandledEventPublished;

        /// <summary>Event signature for when a weak/untyped event is sent and there is at least one listener for it.</summary>
        /// <param name="e">The event instance being published.</param>
        public delegate void WeakEventPublishedDelegate(object e);

        /// <summary>Raised when a weak/untyped event is sent and there is at least one listener for it.</summary>
        public static event WeakEventPublishedDelegate? OnWeakEventPublished;

        /// <summary>Raised when a weak/untyped event is sent but there are no listeners for it.</summary>
        public static event WeakEventPublishedDelegate? OnUnhandledWeakEventPublished;

		/// <summary>Event signature for an event listener that can be used to subscribe to events.</summary>
		public delegate void EventListener<in T>(T e) where T : GameEvent;

        #region Lifetime / Domain Reload

		private static bool _initialized;
		private static bool _isQuitting;

		// Cleanup tick config (static defaults).
		private static float _cleanupIntervalSeconds = 30f;
		private static bool _logCleanupWarnings = true;
		private static float _timeUntilNextCleanup;

		private static Dictionary<Type, EventQueue> _queues = new();

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void SubsystemRegistration_ResetStatics()
		{
			// Supports "Enter Play Mode Options" with disabled domain reload.
			_isQuitting = false;
			_initialized = false;

			_onInitializedBuffered = null;

			OnEventPublished = null;
			OnUnhandledEventPublished = null;
			OnWeakEventPublished = null;
			OnUnhandledWeakEventPublished = null;

			_cleanupIntervalSeconds = 30f;
			_logCleanupWarnings = true;
			_timeUntilNextCleanup = 0f;

			_queues = new Dictionary<Type, EventQueue>();

			PlayerLoopHook.Uninstall();
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
		private static void AfterAssembliesLoaded_Initialize()
			=> EnsureInitialized();

		private static void EnsureInitialized()
		{
			if (_initialized)
				return;

			// If we're already quitting (rare edge case), don't initialise or accept subscriptions.
			if (_isQuitting)
				return;

			_initialized = true;

			// Track quitting robustly.
			Application.quitting -= OnApplicationQuitting;
			Application.quitting += OnApplicationQuitting;

			// Install our periodic clean-up tick into the PlayerLoop.
			PlayerLoopHook.Install();

			// Flush buffered init handlers.
			if (_onInitializedBuffered != null)
			{
				try { _onInitializedBuffered.Invoke(); }
				finally { _onInitializedBuffered = null; }
			}
		}

		private static void OnApplicationQuitting()
		{
			_isQuitting = true;

			// Stop ticking immediately (avoid touching Unity APIs / Time during teardown).
			PlayerLoopHook.Uninstall();

			// We intentionally do NOT clear queues here: some shutdown paths still call into code
			// that might try to unsubscribe; we just ignore unsubscribes during quit.
		}

		private static bool RejectIfQuitting(string operation)
		{
			if (!_isQuitting)
				return false;

			Debug.LogError($"[{nameof(GameEventSystem)}] Attempted to {operation} while the application is quitting. Subscription operations are not allowed during quit.");
			return true;
		}

		#endregion

        #region Public API

		/// <summary>Raise an event to all registered listeners of this event type.</summary>
		public static void Publish<T>(T eventObj) where T : GameEvent
		{
			EnsureInitialized();
			if (!_initialized)
				return;

			if (_isQuitting)
				return; // During quit: ignore (avoid noisy errors during teardown).

			Publish_Internal(eventObj);
		}

		/// <summary>Raise an event to all registered listeners of a non-compile-time-known event type.</summary>
		/// <remarks>Prefer <see cref="Publish{T}"/> where possible.</remarks>
		public static void PublishWeak(object eventObj, Type eventType)
		{
			EnsureInitialized();
			if (!_initialized)
				return;

			if (_isQuitting)
				return;

			PublishWeak_Internal(eventObj, eventType);
		}

		/// <inheritdoc cref="PublishWeak(object, Type)"/>
		public static void PublishWeak(GameEvent eventObj) => PublishWeak(eventObj, eventObj.GetType());

		/// <summary>Subscribe to an event (typically in OnEnable).</summary>
		public static void Subscribe<T>(in EventListener<T> callback) where T : GameEvent
		{
			if (RejectIfQuitting("subscribe to an event"))
				return;

			EnsureInitialized();
			if (!_initialized)
				return;

			Subscribe_Internal(callback);
		}

		/// <summary>
		/// Subscribe to an event, but only invoke the callback once. Once raised, it will be automatically unsubscribed.
		/// </summary>
		public static void SubscribeOneShot<T>(EventListener<T> callback) where T : GameEvent
		{
			if (RejectIfQuitting("subscribe to an event"))
				return;

			Subscribe<T>(OneShotCallback);
			return;

			void OneShotCallback(T e)
			{
				// Unsubscribes during quit are silently ignored by design.
				Unsubscribe<T>(OneShotCallback);
				callback(e);
			}
		}

		/// <summary>Unsubscribe from an event (typically in OnDisable).</summary>
		public static void Unsubscribe<T>(in EventListener<T> callback) where T : GameEvent
		{
            // If the event is a lambda or anonymous method, it won't be possible to unsubscribe it (since the caller won't have a reference to the delegate instance). In that case, we log an error to warn the user, but we don't throw an exception since there's no way to recover from this.
            if (callback.Method.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false))
            {
                Debug.LogError($"[{nameof(GameEventSystem)}] Attempted to unsubscribe a lambda or anonymous method from event '{typeof(T)}'. This is not supported since the delegate instance cannot be referenced for unsubscription. Please use a named method or keep a reference to the delegate instance if you need to unsubscribe later.");
                return;
            }

			// During quit: silently ignore (requested behaviour).
			if (_isQuitting)
				return;

			if (!_initialized)
				return;

			Unsubscribe_Internal(callback);
		}

		/// <summary>Check if an event of the given type has ever been published at least once.</summary>
		public static bool HasEventPublishedAtLeastOnce<T>() where T : GameEvent
		{
			if (!_initialized)
				return false;

			if (_queues.TryGetValue(typeof(T), out var queue) && queue is EventQueue<T> typedQueue)
				return typedQueue.HasPublishedAtLeastOnce;

			return false;
		}

		/// <summary>Manually trigger clean-up of destroyed listeners for all event types.</summary>
		public static int CleanupDestroyedListenersNow()
		{
			if (_isQuitting || !_initialized)
				return 0;

			return PerformCleanup(isImmediateCleanup: false);
		}

		/// <summary>Configure periodic clean-up of destroyed listeners. Set interval &lt;= 0 to disable.</summary>
		public static void ConfigureCleanup(float intervalSeconds, bool logWarnings)
		{
			_cleanupIntervalSeconds = intervalSeconds;
			_logCleanupWarnings = logWarnings;
		}

		/// <summary>Get all listeners for a given event type (debugging).</summary>
		public static Delegate[] GetListeners(Type eventType)
		{
			if (!_initialized)
				return Array.Empty<Delegate>();

			return _queues.TryGetValue(eventType, out var queue)
				? queue.GetListeners()
				: Array.Empty<Delegate>();
		}

		/// <summary>Get all listeners for a given event instance (debugging).</summary>
		public static Delegate[] GetListeners(GameEvent eventObj) => GetListeners(eventObj.GetType());

		#endregion

        #region Internals

		private static void Publish_Internal<T>(T eventObj) where T : GameEvent
		{
			var eventType = typeof(T);

			if (!_queues.TryGetValue(eventType, out var queue))
			{
				OnUnhandledEventPublished?.Invoke(eventObj);
				return;
			}

			if (queue is EventQueue<T> typedQueue)
			{
				OnEventPublished?.Invoke(eventObj);
				typedQueue.Invoke(eventObj);

				// If destroyed listeners caused exceptions, invoke triggers immediate clean-up.
				// (The typed queue calls PerformCleanup via this static method.)
			}
			else
			{
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to publish event '{eventType}' with wrong queue type {queue.GetType()} (expected {typeof(EventQueue<T>)}).");
			}
		}

		private static void PublishWeak_Internal(object eventObj, Type eventType)
		{
			if (!_queues.TryGetValue(eventType, out var queue))
			{
				OnUnhandledWeakEventPublished?.Invoke(eventObj);
				return;
			}

			OnWeakEventPublished?.Invoke(eventObj);
			queue.InvokeDynamic(eventObj, eventType);
		}

		private static void Subscribe_Internal<T>(in EventListener<T> callback) where T : GameEvent
		{
			var eventType = typeof(T);

			if (!_queues.TryGetValue(eventType, out var queue))
			{
				queue = new EventQueue<T>();
				_queues.Add(eventType, queue);
			}

			if (queue is EventQueue<T> typedQueue)
				typedQueue.AddListener(callback);
			else
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to subscribe event '{eventType}' with wrong queue type.");
		}

		private static void Unsubscribe_Internal<T>(in EventListener<T> callback) where T : GameEvent
		{
			var eventType = typeof(T);

			if (!_queues.TryGetValue(eventType, out var queue))
				return;

			if (queue is EventQueue<T> typedQueue)
				typedQueue.RemoveListener(callback);
			else
				Debug.LogError($"[{nameof(GameEventSystem)}] Trying to unsubscribe event '{eventType}' with wrong queue type.");
		}

		private static int PerformCleanup(bool isImmediateCleanup)
		{
			if (_queues.Count == 0)
				return 0;

			var totalCleaned = 0;

			// Iterate copy to avoid issues if listeners mutate subscriptions during clean-up.
			foreach (var pair in _queues)
			{
				var cleaned = pair.Value.CleanupDestroyedListeners();
				if (cleaned <= 0)
					continue;

				totalCleaned += cleaned;

				if (_logCleanupWarnings)
				{
					var cleanupType = isImmediateCleanup ? "Exception-triggered" : "Periodic/manual";
					Debug.LogWarning($"[{nameof(GameEventSystem)}] {cleanupType} cleanup: removed {cleaned} destroyed event listener(s) for event type '{pair.Key.Name}'.\n" +
					                 "This indicates that some objects forgot to unsubscribe from events in OnDestroy/OnDisable.");
				}
			}

			return totalCleaned;
		}

		private static void TickCleanup()
		{
			if (_isQuitting || !_initialized)
				return;

			if (_cleanupIntervalSeconds <= 0f)
				return;

			_timeUntilNextCleanup -= Time.unscaledDeltaTime;
			if (_timeUntilNextCleanup > 0f)
				return;

			_timeUntilNextCleanup = _cleanupIntervalSeconds;
			PerformCleanup(isImmediateCleanup: false);
		}

		#endregion

        #region PlayerLoop Hook

		private static class PlayerLoopHook
		{
			private static bool _installed;

			public static void Install()
			{
				if (_installed)
					return;

				var loop = PlayerLoop.GetCurrentPlayerLoop();
				InjectInto(ref loop);
				PlayerLoop.SetPlayerLoop(loop);

				_installed = true;
			}

			public static void Uninstall()
			{
				if (!_installed)
					return;

				var loop = PlayerLoop.GetCurrentPlayerLoop();
				RemoveFrom(ref loop);
				PlayerLoop.SetPlayerLoop(loop);

				_installed = false;
			}

			private static void InjectInto(ref PlayerLoopSystem root)
			{
				// Put us late-ish so most OnDisable/OnDestroy has happened, but still per-frame.
				// We'll inject into PostLateUpdate.
				InjectIntoSubsystem<PostLateUpdate>(ref root, TickCleanup);
			}

			private static void RemoveFrom(ref PlayerLoopSystem root)
			{
				RemoveFromSubsystem<PostLateUpdate>(ref root);
			}

			private static void InjectIntoSubsystem<TSubsystem>(ref PlayerLoopSystem root, PlayerLoopSystem.UpdateFunction fn)
			{
				if (root.subSystemList == null)
					return;

				for (int i = 0; i < root.subSystemList.Length; i++)
				{
					ref var sys = ref root.subSystemList[i];
					if (sys.type != typeof(TSubsystem))
						continue;

					var list = sys.subSystemList ?? Array.Empty<PlayerLoopSystem>();
					// Prevent duplicates.
					for (int j = 0; j < list.Length; j++)
					{
						if (list[j].type == typeof(GameEventSystem))
							return;
					}

					var newList = new PlayerLoopSystem[list.Length + 1];
					Array.Copy(list, newList, list.Length);

					newList[^1] = new PlayerLoopSystem
					{
						type = typeof(GameEventSystem),
						updateDelegate = fn
					};

					sys.subSystemList = newList;
					return;
				}
			}

			private static void RemoveFromSubsystem<TSubsystem>(ref PlayerLoopSystem root)
			{
				if (root.subSystemList == null)
					return;

				for (int i = 0; i < root.subSystemList.Length; i++)
				{
					ref var sys = ref root.subSystemList[i];
					if (sys.type != typeof(TSubsystem))
						continue;

					var list = sys.subSystemList;
					if (list == null || list.Length == 0)
						return;

					var idx = -1;
					for (int j = 0; j < list.Length; j++)
					{
						if (list[j].type == typeof(GameEventSystem))
						{
							idx = j;
							break;
						}
					}

					if (idx < 0)
						return;

					if (list.Length == 1)
					{
						sys.subSystemList = Array.Empty<PlayerLoopSystem>();
						return;
					}

					var newList = new PlayerLoopSystem[list.Length - 1];
					if (idx > 0) Array.Copy(list, 0, newList, 0, idx);
					if (idx < list.Length - 1) Array.Copy(list, idx + 1, newList, idx, list.Length - idx - 1);

					sys.subSystemList = newList;
					return;
				}
			}
		}

		#endregion

        #region Event Queues

		private abstract class EventQueue
		{
			public abstract void InvokeDynamic(object eventObj, Type eventType);
			public abstract Delegate[] GetListeners();
			public abstract int CleanupDestroyedListeners();
		}

		private sealed class EventQueue<T> : EventQueue where T : GameEvent
		{
			private event EventListener<T>? _csEvent;

			public void AddListener(in EventListener<T> listener) => _csEvent += listener;
			public void RemoveListener(in EventListener<T> listener) => _csEvent -= listener;

			public bool HasPublishedAtLeastOnce { get; private set; }

			public void Invoke(in T eventObj)
			{
				HasPublishedAtLeastOnce = true;

				var invocationList = _csEvent?.GetInvocationList();
				if (invocationList is not { Length: > 0 })
					return;

				var ln = invocationList.Length;
				var hadExceptionFromDestroyedObject = false;

				for (int i = 0; i < ln; i++)
				{
					var listener = invocationList[i];
					try
					{
						((EventListener<T>)listener)(eventObj);
					}
					catch (Exception e)
					{
						Debug.LogError($"[{nameof(GameEventSystem)}] Exception while invoking event listener {i + 1}/{ln} ({listener.Method.Name}) for event {typeof(T)}. Individual listener will be skipped (but invocation will continue.)");
						Debug.LogException(e);

						if (IsListenerTargetDestroyed(listener))
							hadExceptionFromDestroyedObject = true;
					}
				}

				if (hadExceptionFromDestroyedObject && !_isQuitting && _initialized)
					PerformCleanup(isImmediateCleanup: true);
			}

			private static bool IsListenerTargetDestroyed(Delegate listener)
			{
				if (listener.Target == null)
					return false;

				if (listener.Target is UnityEngine.Object obj)
				{
					try { return obj == null; }
					catch { return true; }
				}

				if (listener.Target is Component cmp)
				{
					try { return cmp == null || cmp.gameObject == null; }
					catch { return true; }
				}

				return false;
			}

			public override void InvokeDynamic(object eventObj, Type eventType)
			{
				if (eventObj is T typed)
					Invoke(typed);
				else
					Debug.LogError($"[{nameof(GameEventSystem)}] Trying to publish event '{eventType}' with wrong runtime payload type.");
			}

			public override Delegate[] GetListeners()
				=> _csEvent?.GetInvocationList() ?? Array.Empty<Delegate>();

			public override int CleanupDestroyedListeners()
			{
				if (_csEvent == null)
					return 0;

				var invocationList = _csEvent.GetInvocationList();
				var cleanedCount = 0;
				EventListener<T>? newEvent = null;

				foreach (var listener in invocationList)
				{
					if (IsListenerTargetDestroyed(listener))
					{
						cleanedCount++;
						continue;
					}

					newEvent += (EventListener<T>)listener;
				}

				if (cleanedCount == 0)
					return 0;

				_csEvent = newEvent;
				return cleanedCount;
			}
		}

        #endregion
	}
}