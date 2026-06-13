using UnityEngine;

namespace Neonalig.GameEvents
{
    /// <summary>
    /// Delegate for defining conditions on events when waiting for them in a coroutine.
    /// </summary>
    /// <typeparam name="T"> The type of event to define the condition for. Must implement <see cref="GameEvent"/>. </typeparam>
    /// <param name="e"> The event instance to evaluate the condition on. </param>
    /// <returns> True if the condition is met and the wait should end, false otherwise. </returns>
    public delegate bool EventCondition<in T>(T e) where T : GameEvent;

    /// <summary>
	/// Wait for a specific event to be sent before continuing execution in a coroutine.
	/// </summary>
	/// <typeparam name="T"> The type of event to wait for. Must implement <see cref="GameEvent"/>. </typeparam>
	/// <seealso cref="WaitForEventIfNotYetPublished{T}"/>
	public sealed class WaitForEvent<T> : CustomYieldInstruction where T : GameEvent
	{
		private readonly EventCondition<T>? _condition;
		private bool _conditionMet = false;

		public T? Event { get; private set; }

		public WaitForEvent(in EventCondition<T>? condition = null)
		{
			_condition = condition;
			GameEventSystem.Subscribe<T>(OnEventReceived);
		}

		public override bool keepWaiting
		{
			get
			{
				if (_conditionMet)
				{
					GameEventSystem.Unsubscribe<T>(OnEventReceived);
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
				GameEventSystem.Unsubscribe<T>(OnEventReceived);
			}
		}
	}
}