# Neonalig Game Event System

A flexible and type-safe event system for Unity, providing a global message bus for decoupled communication between game systems.

## Features

* **Type-Safe Events** – Strongly-typed event system with compile-time safety
* **Global Message Bus** – Centralized event handling via singleton pattern
* **Event Viewer** – Real-time monitoring of events in the Unity Editor
* **Coroutine Support** – Wait for specific events in coroutines
* **Automatic Cleanup** – Removes destroyed listeners to prevent memory leaks
* **One-Shot Subscriptions** – Subscribe to events that automatically unsubscribe after firing once

## Core Components

### GameEvent

Base class for all custom events. Create your own events by inheriting from `GameEvent`:

```csharp
using Neonalig.GameEvents;

[System.Serializable]
public class PlayerDiedEvent : GameEvent
{
    public int lives;
    public Vector3 deathPosition;
}

[System.Serializable]
public class LevelCompleteEvent : GameEvent
{
    public int score;
    public float completionTime;
}
```

### GameEventSystem

The central singleton managing all event subscriptions and dispatching. Automatically initialized on first access.

### GameEventViewer

Editor window for monitoring events at runtime. Access via **Neonalig ▸ View ▸ Game Events**.

Features:
* Real-time event feed
* Search and filter events
* Stack trace viewing
* Collapse duplicate events
* Listener count display

## Usage

### Sending Events

```csharp
using Neonalig.GameEvents;
using UnityEngine;

public class Player : MonoBehaviour
{
    private int lives = 3;
    
    public void TakeDamage()
    {
        lives--;
        if (lives <= 0)
        {
            // Send event to notify all listeners
            GameEventSystem.SendEvent(new PlayerDiedEvent
            {
                lives = lives,
                deathPosition = transform.position
            });
        }
    }
}
```

### Subscribing to Events

```csharp
using Neonalig.GameEvents;
using UnityEngine;

public class UIManager : MonoBehaviour
{
    private void OnEnable()
    {
        // Subscribe to event in OnEnable
        GameEventSystem.SubscribeToEvent<PlayerDiedEvent>(OnPlayerDied);
    }
    
    private void OnDisable()
    {
        // Unsubscribe in OnDisable to prevent memory leaks
        GameEventSystem.UnsubscribeFromEvent<PlayerDiedEvent>(OnPlayerDied);
    }
    
    private void OnPlayerDied(PlayerDiedEvent e)
    {
        Debug.Log($"Player died at {e.deathPosition} with {e.lives} lives remaining");
        ShowGameOverScreen();
    }
}
```

### One-Shot Subscriptions

Subscribe to an event that automatically unsubscribes after the first invocation:

```csharp
private void Start()
{
    // Only handle the first time this event fires
    GameEventSystem.SubscribeOneShotToEvent<LevelCompleteEvent>(OnFirstLevelComplete);
}

private void OnFirstLevelComplete(LevelCompleteEvent e)
{
    Debug.Log("First level completed! Showing tutorial tip.");
    // This will only be called once, then automatically unsubscribed
}
```

### Coroutine Support

Wait for events in coroutines:

```csharp
using System.Collections;
using Neonalig.GameEvents;
using UnityEngine;

public class GameController : MonoBehaviour
{
    private IEnumerator GameSequence()
    {
        // Wait for player to die
        yield return new WaitForEvent<PlayerDiedEvent>();
        
        Debug.Log("Player died, showing death screen...");
        yield return new WaitForSeconds(2f);
        
        // Wait for level complete with condition
        var wait = new WaitForEvent<LevelCompleteEvent>(e => e.score > 1000);
        yield return wait;
        
        Debug.Log($"High score level complete: {wait.Event.score}");
    }
    
    private IEnumerator WaitForEventOnce()
    {
        // Only wait if event hasn't fired yet; otherwise continue immediately
        yield return new WaitForEventIfNotYetFired<LevelCompleteEvent>();
        
        Debug.Log("Level complete event has fired at least once");
    }
}
```

### Checking Event History

```csharp
// Check if an event has ever been fired
if (GameEventSystem.HasEventFiredAtLeastOnce<PlayerDiedEvent>())
{
    Debug.Log("Player has died at least once this session");
}
```

## Best Practices

### Subscribe/Unsubscribe Pattern

Always unsubscribe in `OnDisable` or `OnDestroy`:

```csharp
private void OnEnable()
{
    GameEventSystem.SubscribeToEvent<MyEvent>(HandleEvent);
}

private void OnDisable()
{
    GameEventSystem.UnsubscribeFromEvent<MyEvent>(HandleEvent);
}
```

### Event Design

Keep events simple and focused:

```csharp
// ✓ Good - focused, contains relevant data
[System.Serializable]
public class EnemyDefeatedEvent : GameEvent
{
    public int scoreValue;
    public EnemyType type;
}

// ✗ Avoid - too much coupling
[System.Serializable]
public class EnemyDefeatedEvent : GameEvent
{
    public Enemy enemyReference; // Don't pass object references
    public GameController controller; // Don't couple to specific systems
}
```

### Use Strong Typing

Prefer `SendEvent<T>()` over weakly-typed alternatives:

```csharp
// ✓ Preferred - compile-time type safety
GameEventSystem.SendEvent(new PlayerDiedEvent { lives = 0 });

// ✗ Avoid unless necessary (e.g., network sync)
GameEventSystem.SendEventWeak(eventObj, eventType);
```

## Advanced Features

### Automatic Listener Cleanup

The system automatically cleans up destroyed listeners to prevent memory leaks. Configure in the `GameEventSystem` inspector:

* **Cleanup Interval** – How often to check for destroyed listeners (default: 30 seconds)
* **Log Cleanup Warnings** – Whether to log when listeners are cleaned up

You can also manually trigger cleanup:

```csharp
GameEventSystem.CleanupDestroyedListenersNow();
```

### Initialization Callback

Run code when the event system initializes:

```csharp
private void Awake()
{
    GameEventSystem.OnInitialized += OnEventSystemReady;
}

private void OnEventSystemReady()
{
    Debug.Log("Event system ready!");
    // If already initialized, this fires immediately
}
```

## Installation

### Option 1 - Package Manager (Recommended)

1. Open **Window ▸ Package Manager**
2. Click **➕**
3. Select **Install package from Git URL…**
4. Paste:

```
https://github.com/Neonalig/com.neonalig.gameevents.git#v1.0.0
```

Supported suffixes:

* `#v1.0.0` – tag
* `#main` – branch
* `#<commit-hash>` – exact commit

> **Tip:** Using a tag or commit hash is recommended for reproducible builds.

---

### Option 2 - `manifest.json`

Add to `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.neonalig.gameeventsystem": "https://github.com/Neonalig/com.neonalig.gameevents.git#v1.0.0"
  }
}
```

---

### Option 3 - Local Package

If you are consuming this from a local package or a scoped registry, use the package name directly:

```json
{
  "dependencies": {
    "com.neonalig.gameeventsystem": "1.0.0"
  }
}
```

### Requirements

* Unity **2021.3 LTS** or newer

## Dependencies

This package depends on:
* `com.neonalig.core` – Core utilities and singleton implementation

## License

See [LICENSE.md](LICENSE.md) for details.
