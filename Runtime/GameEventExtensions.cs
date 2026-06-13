namespace Neonalig.GameEvents
{
    public static class GameEventExtensions
    {
        /// <summary>
        /// Raise this event through the <see cref="GameEventSystem"/>.
        /// </summary>
        /// <remarks>
        /// This is a convenience shorthand equivalent to calling <see cref="GameEventSystem.Publish{T}(T)"/> with the event instance as the argument.
        /// </remarks>
        /// <typeparam name="T"> The type of the event. Must implement <see cref="GameEvent"/>. </typeparam>
        /// <param name="gameEvent"> The event instance to send. </param>
        /// <returns> The event instance that was sent (e.g. for chaining purposes with networked events). </returns>
        public static T Publish<T>(this T gameEvent) where T : GameEvent
        {
            GameEventSystem.Publish(gameEvent);
            return gameEvent;
        }

        /// <summary>
        /// Raise this event through the <see cref="GameEventSystem"/>
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is a convenience shorthand equivalent to calling <see cref="GameEventSystem.PublishWeak(GameEvent)"/> with the event instance as the argument.<br/>
        /// </para>
        /// <para>
        /// Where possible, it's generally recommended to use the generic <see cref="Publish{T}(T)"/> method instead of this one, as it provides better type safety and performance. However, this method can be useful for cases where the event type is not known at compile time or when working with non-generic code.
        /// </para>
        /// </remarks>
        /// <param name="gameEvent"> The event instance to send. </param>
        /// <returns> The event instance that was sent (e.g. for chaining purposes with networked events). </returns>
        public static object PublishWeak(this GameEvent gameEvent)
        {
            GameEventSystem.PublishWeak(gameEvent);
            return gameEvent;
        }
    }
}