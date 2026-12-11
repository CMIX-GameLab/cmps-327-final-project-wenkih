using System.Collections.Generic;
using Unity.AI.Navigation;
using UnityEngine;
using UnityEngine.UI;

// Keeps both hordes idle until the player enters, grants the starting inventory, and owns the room's messages.
// The BoxCollider describes the room interior; checking its bounds directly avoids missed trigger callbacks.
[DefaultExecutionOrder(-75)]
[RequireComponent(typeof(BoxCollider))]
public class ArenaEncounter : MonoBehaviour
{
    [SerializeField] private PlayerMovement player;
    [SerializeField] private SuitcaseCombat combat;
    [SerializeField] private NavMeshSurface navigationSurface;
    [SerializeField] private bool rebuildNavigationOnAwake = true;
    [SerializeField, Min(0f)] private float entryGraceSeconds = 3f;
    [SerializeField, Min(0f)] private float notificationSeconds = 2f;
    [SerializeField] private Canvas hudCanvas;
    [SerializeField] private LayerMask enemyLayers = 1 << 8;
    [SerializeField] private BoxCollider[] enemyBoundaries;

    private BoxCollider room;
    private CharacterController playerController;
    private readonly List<HordeSpawner> hordes = new List<HordeSpawner>();
    private readonly List<EnemyImpact> living = new List<EnemyImpact>();
    private bool entered;
    private bool cleared;
    private float combatStartsAt;
    private float notificationEndsAt;
    private Text notification;

    // A fresh position check prevents attacks outside the room before the next Update runs.
    public bool CanFight => entered && !cleared && player != null && !player.IsDead &&
                            Time.time >= combatStartsAt && PlayerIsInside();

    // Bake before HordeSpawner.Awake samples spawn positions. No editor bake is required for the supplied scene.
    private void Awake()
    {
        room = GetComponent<BoxCollider>();
        playerController = player != null ? player.GetComponent<CharacterController>() : null;
        if (enemyBoundaries != null)
        {
            foreach (BoxCollider boundary in enemyBoundaries)
            {
                if (boundary == null) continue;
                // Collider layer overrides affect only these barriers, not the project's global collision matrix.
                boundary.includeLayers = enemyLayers;
                boundary.excludeLayers = ~enemyLayers.value;
                boundary.layerOverridePriority = 100;
                if (playerController != null) Physics.IgnoreCollision(boundary, playerController, true);
            }
        }
        if (navigationSurface != null && rebuildNavigationOnAwake)
        {
            Physics.SyncTransforms();
            navigationSurface.BuildNavMesh();
            if (navigationSurface.navMeshData == null)
                Debug.LogError("Arena NavMesh failed to build; check floor and wall layers.", this);
        }
    }

    private void Start()
    {
        CreateNotification();
        if (player != null)
        {
            player.Died += ShowDeath;
            if (player.IsDead) ShowDeath();
        }
    }

    private void OnDestroy()
    {
        if (player != null) player.Died -= ShowDeath;
        if (notification != null) Destroy(notification.gameObject);
    }

    // Hordes register once when their leader is initialized; their membership lists track remaining enemies.
    public void RegisterHorde(HordeSpawner horde)
    {
        if (horde != null && !hordes.Contains(horde))
            hordes.Add(horde);
    }

    // Convert a world point into the room's local coordinates so the bounds work even if the room is rotated.
    // Margin reserves that much space for an enemy's radius rather than only checking its centre.
    public bool ContainsFloorPoint(Vector3 worldPoint, float margin)
    {
        if (room == null) room = GetComponent<BoxCollider>();
        Vector3 local = room.transform.InverseTransformPoint(worldPoint) - room.center;
        Vector3 half = room.size * 0.5f;
        Vector3 scale = room.transform.lossyScale;
        float xMargin = Mathf.Max(0f, margin) / Mathf.Max(0.001f, Mathf.Abs(scale.x));
        float zMargin = Mathf.Max(0f, margin) / Mathf.Max(0.001f, Mathf.Abs(scale.z));
        return Mathf.Abs(local.x) <= half.x - xMargin &&
               Mathf.Abs(local.z) <= half.z - zMargin;
    }

    private bool PlayerIsInside()
    {
        if (playerController == null || room == null) return false;
        Vector3 feet = playerController.bounds.center;
        feet.y = playerController.bounds.min.y;
        Vector3 local = room.transform.InverseTransformPoint(feet) - room.center;
        // A small tolerance allows the capsule skin to sit slightly below the floor.
        return ContainsFloorPoint(feet, 0f) && Mathf.Abs(local.y) <= room.size.y * 0.5f + 0.3f;
    }

    private void Update()
    {
        if (player == null || player.IsDead) return;

        // Only the first successful entry supplies items and opens the grace window.
        if (!entered && PlayerIsInside())
        {
            if (combat == null || (!combat.StartingLoadoutGranted && !combat.GrantStartingLoadout()))
                return;

            entered = true;
            combatStartsAt = Time.time + Mathf.Max(0f, entryGraceSeconds);
            ShowMessage("ITEMS ACQUIRED", notificationSeconds);
        }

        if (notification != null && Time.time >= notificationEndsAt)
            notification.enabled = false;

        if (!entered || cleared || hordes.Count == 0) return;
        int survivors = 0;
        foreach (HordeSpawner horde in hordes)
        {
            if (horde == null) continue;
            horde.GetLivingMembers(living);
            survivors += living.Count;
        }
        if (survivors == 0)
        {
            cleared = true;
            ShowMessage("ARENA CLEARED", float.PositiveInfinity);
        }
    }

    // Build one non-interactive text element on the existing chamber Canvas, not a competing inventory HUD.
    private void CreateNotification()
    {
        if (hudCanvas == null)
        {
            SuitcaseChamberUI chamber = FindFirstObjectByType<SuitcaseChamberUI>();
            if (chamber != null) hudCanvas = chamber.GetComponentInParent<Canvas>();
        }
        if (hudCanvas == null)
        {
            GameObject canvasObject = new GameObject("Arena Notifications", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            canvasObject.transform.SetParent(transform, false);
            hudCanvas = canvasObject.GetComponent<Canvas>();
            hudCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            hudCanvas.sortingOrder = 20;
            CanvasScaler scaler = canvasObject.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
        }
        GameObject textObject = new GameObject("Arena Notification", typeof(RectTransform), typeof(Text), typeof(Outline));
        textObject.transform.SetParent(hudCanvas.transform, false);
        RectTransform rect = textObject.GetComponent<RectTransform>();
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(850f, 110f);
        rect.anchoredPosition = new Vector2(0f, 75f);
        notification = textObject.GetComponent<Text>();
        notification.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        notification.fontSize = 56;
        notification.fontStyle = FontStyle.Bold;
        notification.alignment = TextAnchor.MiddleCenter;
        notification.color = Color.white;
        notification.raycastTarget = false;
        notification.enabled = false;
        Outline outline = textObject.GetComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.9f);
        outline.effectDistance = new Vector2(2f, -2f);
    }

    private void ShowMessage(string message, float duration)
    {
        if (notification == null) return;
        notification.text = message;
        notification.color = Color.white;
        notification.enabled = true;
        notificationEndsAt = Time.time + duration;
    }

    // The death message replaces any previous message and stays visible until the scene is restarted.
    private void ShowDeath()
    {
        ShowMessage("YOU DIED", float.PositiveInfinity);
        if (notification != null) notification.color = new Color(1f, 0.25f, 0.25f);
    }
}
