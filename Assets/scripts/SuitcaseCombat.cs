using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;

// Owns suitcase sweeps, parries, elemental abilities, landing, item loss and recovery.
// EnemyTestSwing reports hits here; Bomb and dropped-orb components report their physics collisions.
// SuitcaseChamberUI reads this component for the authoritative slots and cooldowns.
// Executes after PlayerMovement so parry and movement state is current before this controller handles a sweep.
[DefaultExecutionOrder(-50)]
public class SuitcaseCombat : MonoBehaviour
{
    // Scene references: suitcase is reparented between the hand and world; guard is its active swing hit volume.
    public Transform suitcase;
    public BoxCollider guard;
    public InputActionReference primary;
    // Exactly four references preserve empty slots in the rotation and allow modulo selection.
    public SuitcaseItem[] slots = new SuitcaseItem[4];
    [Header("Starting Inventory")]
    [SerializeField] private bool startWithEmptySlots;
    [SerializeField] private SuitcaseItem[] startingLoadout = new SuitcaseItem[4];
    private bool startingLoadoutGranted;
    public bool StartingLoadoutGranted => startingLoadoutGranted || !startWithEmptySlots;

    // Copy the same four asset references into the live inventory only once.
    // Re-entering the room cannot restore a dropped item or reset cooldowns.
    public bool GrantStartingLoadout()
    {
        if (!startWithEmptySlots || startingLoadoutGranted || player == null || player.IsDead ||
            slots == null || slots.Length != 4 || startingLoadout == null || startingLoadout.Length != 4)
            return false;

        for (int i = 0; i < 4; i++)
            if (startingLoadout[i] == null)
            {
                Debug.LogError("Assign all four starting items before entering the arena.", this);
                return false;
            }

        for (int i = 0; i < 4; i++)
            if (slots[i] == null)
                slots[i] = startingLoadout[i];

        startingLoadoutGranted = true;
        return true;
    }

    // Stop airborne routines without disabling this component, since OnDisable restores lost items.
    public void StopForDeath()
    {
        StopAllCoroutines();
        if (GroundCase == this)
            GroundCase = null;
        if (hand != null)
            Attach();
        guard.enabled = false;
    }
    public LayerMask enemies, floor;

    // Sweep timing/force and the physical suitcase's rise, landing, retrieval, and landing-blast settings.
    [Min(.05f)] public float sweepSeconds = .2f;
    public float spinPush = 2f, riseHeight = 2f, hoverSpeed = 6f;
    public float fallSpeed = 5f;
    [FormerlySerializedAs("homingSpeed"), Min(.1f)]
    public float landingCorrectionSpeed = 3f;
    public float pickupRadius = 1f, clearanceRadius = 2.5f, landingPush = 6f;

    // Landing search remains bounded and validates floor, obstacle clearance, and reachable NavMesh positions.
    [Header("Perfect Parry Landing")]
    [Min(.1f)] public float minimumLandingDistance = 3f;
    [Min(.1f)] public float maximumLandingDistance = 5f;
    [Min(1)] public int landingSearchAttempts = 16;
    [Min(0f)] public float landingPickupDelay = .75f;
    [Min(.1f)] public float landingNavMeshSampleRadius = 1.5f;
    [SerializeField] private int landingNavMeshAgentTypeId;

    // Item-loss settings retain the dropped item's original slot and prevent attacks from removing items too quickly.
    [Header("Lost Item")]
    [SerializeField] private DroppedSuitcaseItem droppedItemPrefab;
    [Min(0f)] public float itemLossProtectionTime = 1.25f;
    [Min(0f)] public float droppedItemPickupDelay = 0.8f;
    [Min(0.1f)] public float droppedItemPickupRadius = 1.4f;

    // Orb appearance is per instance; MaterialPropertyBlock overrides keep the shared glass material unchanged.
    [Header("Orb Appearance")]
    [SerializeField] private Material orbGlassMaterial;
    [FormerlySerializedAs("droppedItemScale"), Min(0.1f)]
    [SerializeField] private float orbDiameter = 0.8f;
    [Range(0f, 1f)] [SerializeField] private float orbGlassOpacity = 0.25f;
    [Range(0f, 1f)] [SerializeField] private float orbGlassSmoothness = 0.9f;
    [Range(0.1f, 1f)] [SerializeField] private float orbIconDiameterFraction = 0.65f;

    // Inspector-editable colors correspond to Bomb, Shock, Punch, and Wind item sprites.
    [Header("Elemental Tints")]
    [SerializeField] private Color bombOrbTint = new Color(168f / 255f, 85f / 255f, 247f / 255f);
    [SerializeField] private Color shockOrbTint = new Color(37f / 255f, 217f / 255f, 208f / 255f);
    [SerializeField] private Color punchOrbTint = new Color(239f / 255f, 68f / 255f, 68f / 255f);
    [SerializeField] private Color windOrbTint = Color.white;

    // Ejection parameters control spawn clearance, target selection, ballistic arc, bounce, and one-time impact.
    [Header("Orb Ejection")]
    [Min(0f)] public float droppedItemSpawnHeightOffset = 0.5f;
    [Min(0.1f)] public float droppedItemTargetRadius = 5f;
    [FormerlySerializedAs("droppedItemUpwardSpeed"), Min(0.1f)]
    public float droppedItemArcHeight = 1.5f;
    [Min(0.1f)] public float droppedItemFallbackDistance = 1.5f;
    [Min(0f)] public float droppedItemMinimumLaunchSpeed = 1f;
    [Min(0.1f)] public float droppedItemMaximumLaunchSpeed = 12f;
    [Min(0f)] public float droppedItemPlayerCollisionIgnoreDuration = 0.35f;
    [Range(0f, 1f)] public float droppedItemBounce = 0.65f;
    [Min(0f)] public float droppedItemMinimumImpactSpeed = 0f;
    [Min(0f)] public float droppedItemEnemyDamage = 5f;
    [Min(0f)] public float droppedItemEnemyKnockback = 2f;
    [HideInInspector] public float droppedItemOutwardSpeed = 3f;
    // Applied to an attacker when a perfect parry selects an empty slot.
    [Min(0f)] public float emptySlotParryDebuffSeconds = 0.4f;
    // Runtime state is the single source of truth consumed by input, enemy movement, and the chamber HUD.
    public bool Held { get; private set; } = true;
    public bool Grounded { get; private set; }
    // Shared reference to the currently grounded suitcase, used by enemy clearance logic.
    public static SuitcaseCombat GroundCase { get; private set; }
    // Current gameplay slot index; empty slots remain valid positions in the rotation.
    public int Slot { get; private set; }
    // Alias used by the chamber HUD to read the selected slot index.
    public int SelectedSlotIndex => Slot;
    // Number of completed 360-degree sweeps, including wraps from slot 3 to slot 0.
    public int CompletedSweepCount { get; private set; }
    // Raised after a full 360-degree sweep so the chamber UI can animate one slot rotation.
    public event Action<int> SweepCompleted;
    Transform hand;
    Vector3 grip;
    Quaternion gripRotation;
    PlayerMovement player;
    float turn;
    float nextItemLossAt;
    // Prevent multiple colliders from applying more than one light hit to the same enemy per sweep.
    readonly HashSet<EnemyImpact> struck = new HashSet<EnemyImpact>();
    // Tracks spawned orbs so scene/component cleanup can restore any item not yet retrieved.
    readonly HashSet<DroppedSuitcaseItem> droppedItems = new HashSet<DroppedSuitcaseItem>();
    // Reused for complete-path checks while choosing a suitcase landing point.
    NavMeshPath landingPath;
    CharacterController playerController;
    // Optional muzzle; the suitcase center is used when no muzzle is assigned.
    [SerializeField] private Transform bombMuzzle;
    // Set only after landing; prevents immediate automatic reattachment.
    float pickupAvailableAt;
    // The current implementation stores one cooling element identifier; it does not track a separate timer here.
    bool hasCoolingElement;
    SuitcaseItem.Move coolingElement;
    // Runtime-created LineRenderer material shared by temporary Shock arcs.
    Material shockArcMaterial;
    // Cache player, hand, and controller references and preserve the original grip pose for later reattachment. The
    // fixed four-slot shape is validated because slot advancement uses modulo four.
    void Awake()
    {
        player = GetComponent<PlayerMovement>();
        playerController = GetComponent<CharacterController>();
        landingPath = new NavMeshPath();
        hand = suitcase.parent;
        grip = suitcase.localPosition;
        gripRotation = suitcase.localRotation;
        if (slots == null || slots.Length != 4)
        {
            Debug.LogError("SuitcaseCombat requires exactly four item slots.", this);
            enabled = false;
            return;
        }
        if (startWithEmptySlots)
            System.Array.Clear(slots, 0, slots.Length);
    }

    // Enable the configured primary attack action while this combat component is active.
    void OnEnable() { primary.action.Enable(); }

    // Stop flight routines and clean up outstanding orbs. Any item still owned by an orb is restored before the orb is
    // destroyed, preventing item loss when the component or scene is disabled.
    void OnDisable()
    {
        primary.action.Disable();
        StopAllCoroutines();
        foreach (DroppedSuitcaseItem dropped in droppedItems)
        {
            if (dropped == null) continue;

            dropped.Claim();
            if ((player == null || !player.IsDead) && slots != null && dropped.OriginalSlot >= 0 && dropped.OriginalSlot < slots.Length &&
                slots[dropped.OriginalSlot] == null)
                slots[dropped.OriginalSlot] = dropped.Item;

            Destroy(dropped.gameObject);
        }
        droppedItems.Clear();
        nextItemLossAt = 0f;
        pickupAvailableAt = 0f;
        if (GroundCase == this) GroundCase = null;
        if (hand != null) Attach();
        if (player != null && player.IsDead) guard.enabled = false;
    }

    // Reparent the suitcase to its cached hand pose and restore normal held-guard state.
    void Attach()
    {
        suitcase.SetParent(hand, false);
        suitcase.SetLocalPositionAndRotation(grip, gripRotation);
        Held = true;
        Grounded = false;
        pickupAvailableAt = 0f;
        guard.enabled = true;
        turn = 0;
        struck.Clear();
    }

    // Handles grounded suitcase pickup and samples held attack rotation in small steps. Each enemy is hit once per
    // completed sweep; releasing input or guarding cancels an incomplete sweep.
    void Update()
    {
        if (player == null || player.IsDead) return;

        // A landed suitcase can only be picked up after its delay and when the player reaches it.
        if (!Held)
        {
            if (Grounded && Time.time >= pickupAvailableAt &&
                Vector3.Distance(
                    suitcase.position,
                    GetComponent<CharacterController>().ClosestPointOnBounds(suitcase.position)
                ) <= pickupRadius)
            {
                GroundCase = null;
                Attach();
            }
            return;
        }

        // Guard input or released attack input resets an unfinished rotation without advancing the slot.
        if (player.IsParryHeld || !primary.action.IsPressed())
        {
            turn = 0;
            struck.Clear();
            suitcase.SetLocalPositionAndRotation(grip, gripRotation);
            return;
        }

        // Sample the arc between frames so a quick swing can still hit a thin target.
        float travel = Time.deltaTime / Mathf.Max(.05f, sweepSeconds);
        while (travel > .00001f)
        {
            float step = Mathf.Min(travel, 1f / 36f, 1f - turn);
            turn += step;
            travel -= step;
            // Quaternion rotation applies the accumulated sweep angle to the saved local grip pose.
            Quaternion rotation = Quaternion.AngleAxis(turn * 360f, Vector3.up);
            suitcase.SetLocalPositionAndRotation(rotation * grip, rotation * gripRotation);
            Vector3 scale = guard.transform.lossyScale;
            Vector3 half = Vector3.Scale(guard.size * .5f,
                new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
            // Query each intermediate pose so a fast swing cannot skip a thin collider between rendered frames.
            foreach (Collider col in Physics.OverlapBox(guard.transform.TransformPoint(guard.center),
                     half, guard.transform.rotation, enemies))
            {
                EnemyImpact enemy = col.GetComponentInParent<EnemyImpact>();
                // HashSet.Add is false after the first collider hit for this enemy in the current sweep.
                if (enemy && struck.Add(enemy)) enemy.LightHit(transform.position, spinPush);
            }
            if (turn >= 1f)
            {
                // Modulo arithmetic wraps slot 3 to slot 0 after exactly one full revolution.
                Slot = (Slot + 1) % 4;
                CompletedSweepCount++;
                SweepCompleted?.Invoke(CompletedSweepCount);
                turn = 0;
                struck.Clear();
            }
        }
    }

    // Resolve a guard contact: held blocks use defensive abilities, while perfect parries launch or apply them.
    // Empty or cooling slots skip the ability; attacker and perfect describe the enemy and timing result.
    public void Parried(EnemyImpact attacker, bool perfect)
    {
        if (!Held || !enabled || player == null || player.IsDead || attacker == null) return;
        SuitcaseItem item = slots[Slot];
        Debug.Log($"Parry registered | Item: {(item != null ? item.move.ToString() : "Empty")} | Perfect: {perfect}");
        if (!perfect)
        {
            // Empty slots and cooling items do not execute abilities; they apply only their configured fallback debuff.
            if (!CanActivateElement(item))
            {
                attacker.Debuff(item != null
                    ? item.minorDebuffSeconds
                    : emptySlotParryDebuffSeconds);
                return;
            }

            ActivateHeldAbility(item, attacker);
            RegisterActivatedElement(item);
            return;
        }

        // An empty/cooling item or missing Bomb prefab still produces a safe defensive stagger.
        if (!CanActivateElement(item) ||
            (item.move == SuitcaseItem.Move.Bomb && item.bombPrefab == null))
        {
            attacker.ParryStagger(transform.position);
            return;
        }

        if (item.move == SuitcaseItem.Move.Punch)
        {
            // Perfect Punch resolves in place rather than launching the suitcase through Flight.
            HashSet<EnemyImpact> hit = ApplyPunch(item, true);
            RegisterActivatedElement(item);
            if (!hit.Contains(attacker))
                attacker.ParryStagger(transform.position);
            return;
        }

        // Other perfect-parry abilities detach the suitcase and share the rise/cast/landing coroutine.
        RegisterActivatedElement(item);
        Held = false;
        Grounded = false;
        guard.enabled = false;
        GroundCase = null;
        suitcase.SetParent(null, true);
        Vector3 aim = Vector3.ProjectOnPlane(attacker.transform.position - transform.position, Vector3.up).normalized;
        attacker.ParryStagger(transform.position);
        StartCoroutine(Flight(item, aim, attacker));
    }

    // Return the item asset at a valid slot index, or null for an empty or out-of-range slot.
    public SuitcaseItem GetItemAtSlot(int index)
    {
        return slots != null && index >= 0 && index < slots.Length
            ? slots[index]
            : null;
    }

    // Report whether a slot is empty without changing the four-slot rotation.
    public bool IsSlotEmpty(int index) => GetItemAtSlot(index) == null;

    // Report whether this item's element is cooling down; the slot remains visible while cooling.
    public bool IsSlotOnCooldown(int index)
    {
        SuitcaseItem item = GetItemAtSlot(index);
        return item != null && hasCoolingElement && item.move == coolingElement;
    }

    // Reject empty slots and the currently cooling element before either held or perfect activation.
    private bool CanActivateElement(SuitcaseItem item)
    {
        return item != null &&
            (!hasCoolingElement || item.move != coolingElement);
    }

    // Record the activated element as the current cooldown without mutating its shared ScriptableObject.
    private void RegisterActivatedElement(SuitcaseItem item)
    {
        hasCoolingElement = true;
        coolingElement = item.move;
    }

    // On an unblocked hit, eject the selected item above the player and protect the remaining items briefly.
    // attackerPosition sets the fallback direction when no living enemy is close; true means the orb was initialized.
    public bool DropSelectedItem(Vector3 attackerPosition)
    {
        if (!enabled || player == null || player.IsDead || player.IsInvincible || Time.time < nextItemLossAt)
            return false;

        int itemSlot = -1;
        // Search forward using modulo arithmetic, but leave empty slot positions unchanged in the rotation.
        for (int offset = 0; offset < slots.Length; offset++)
        {
            int candidate = (Slot + offset) % slots.Length;
            if (slots[candidate] != null)
            {
                itemSlot = candidate;
                break;
            }
        }

        if (itemSlot < 0)
            return false;

        if (playerController == null)
        {
            Debug.LogError("Orb ejection requires the player's CharacterController.", this);
            return false;
        }

        SuitcaseItem item = slots[itemSlot];
        float orbRadius = orbDiameter * 0.5f;
        Bounds playerBounds = playerController.bounds;
        Vector3 spawnPosition = new Vector3(
            playerBounds.center.x,
            playerBounds.max.y + orbRadius + droppedItemSpawnHeightOffset,
            playerBounds.center.z
        );
        // Spawn above the controller bounds plus the sphere radius to prevent initial overlap with the player.
        EnemyImpact target = FindNearestLivingEnemy(
            player.transform.position,
            droppedItemTargetRadius
        );
        Vector3 targetPosition;
        if (target != null)
        {
            targetPosition = target.BodyCenter;
        }
        else
        {
            Vector3 fallbackDirection = Vector3.ProjectOnPlane(
                transform.position - attackerPosition, Vector3.up
            ).normalized;
            if (fallbackDirection.sqrMagnitude < 0.001f)
                fallbackDirection = transform.forward;

            targetPosition = spawnPosition + fallbackDirection * droppedItemFallbackDistance;
            targetPosition.y = playerBounds.min.y + orbRadius;
        }

        // Calculate velocity once; the orb then follows Rigidbody gravity without homing.
        Vector3 launchVelocity = CalculateOrbLaunchVelocity(spawnPosition, targetPosition);
        DroppedSuitcaseItem dropped = CreateDroppedItem(item, itemSlot, spawnPosition);
        if (dropped == null)
            return false;

        bool initialized = dropped.Initialize(
            this,
            player,
            item,
            itemSlot,
            enemies,
            floor,
            droppedItemPickupDelay,
            droppedItemPickupRadius,
            droppedItemMinimumImpactSpeed,
            droppedItemEnemyDamage,
            droppedItemEnemyKnockback,
            droppedItemBounce,
            launchVelocity,
            orbGlassMaterial,
            GetDroppedOrbTint(item.move),
            orbGlassOpacity,
            orbGlassSmoothness,
            item.icon,
            orbIconDiameterFraction,
            player.GetComponentsInChildren<Collider>(true),
            droppedItemPlayerCollisionIgnoreDuration
        );
        if (!initialized)
        {
            dropped.Claim();
            Destroy(dropped.gameObject);
            return false;
        }

        // Only commit item removal after initialization succeeds, so a failed spawn cannot lose the asset reference.
        droppedItems.Add(dropped);
        slots[itemSlot] = null;
        nextItemLossAt = Time.time + itemLossProtectionTime;
        return true;
    }

    // Instantiate the assigned orb prefab, or construct the supported primitive fallback.
    private DroppedSuitcaseItem CreateDroppedItem(
        SuitcaseItem item, int itemSlot, Vector3 position)
    {
        DroppedSuitcaseItem dropped;
        if (droppedItemPrefab != null)
        {
            dropped = Instantiate(droppedItemPrefab, position, Quaternion.identity);
        }
        else
        {
            GameObject orb = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            orb.transform.position = position;
            dropped = orb.AddComponent<DroppedSuitcaseItem>();
        }

        if (dropped == null)
        {
            Debug.LogError("Could not create the dropped item orb.", this);
            return null;
        }

        if (!dropped.gameObject.activeSelf)
            dropped.gameObject.SetActive(true);

        dropped.name = $"{item.name} Dropped Orb (Slot {itemSlot + 1})";
        dropped.transform.localScale = Vector3.one * orbDiameter;

        int projectileLayer = LayerMask.NameToLayer("Projectile");
        if (projectileLayer >= 0)
            SetLayerRecursively(dropped.transform, projectileLayer);
        else
            Debug.LogWarning("Projectile layer is missing; dropped items use the Default layer.", this);

        return dropped;
    }

    // Find the closest active, living enemy inside the target radius using body-centre distance.
    private EnemyImpact FindNearestLivingEnemy(Vector3 origin, float radius)
    {
        float searchRadius = Mathf.Max(0f, radius);
        float nearestDistanceSquared = searchRadius * searchRadius;
        EnemyImpact nearest = null;
        Collider[] nearbyColliders = Physics.OverlapSphere(
            origin,
            searchRadius,
            enemies,
            QueryTriggerInteraction.Ignore
        );

        foreach (Collider nearbyCollider in nearbyColliders)
        {
            EnemyImpact enemy = nearbyCollider.GetComponentInParent<EnemyImpact>();
            if (enemy == null || !enemy.isActiveAndEnabled ||
                !enemy.gameObject.activeInHierarchy || enemy.IsDefeated)
                continue;

            // Squared distances preserve nearest ordering without the cost of a square root per collider.
            float distanceSquared = (enemy.BodyCenter - origin).sqrMagnitude;
            if (distanceSquared > nearestDistanceSquared)
                continue;

            nearestDistanceSquared = distanceSquared;
            nearest = enemy;
        }

        return nearest;
    }

    // Solve a ballistic launch toward a target using Physics.gravity, then clamp the resulting speed. The chosen apex
    // is at least the configured arc height and high enough to reach an elevated target.
    private Vector3 CalculateOrbLaunchVelocity(Vector3 origin, Vector3 target)
    {
        Vector3 gravity = Physics.gravity;
        float gravityMagnitude = gravity.magnitude;
        Vector3 velocity;

        if (gravityMagnitude <= 0.001f)
        {
            velocity = target - origin;
            if (velocity.sqrMagnitude <= 0.001f)
                velocity = Vector3.up;
        }
        else
        {
            Vector3 up = -gravity / gravityMagnitude;
            Vector3 displacement = target - origin;
            float targetHeight = Vector3.Dot(displacement, up);
            float arcHeight = Mathf.Max(
                Mathf.Max(0.01f, droppedItemArcHeight),
                targetHeight + 0.01f
            );
            // From v² = 2gh, choose upward speed for the desired apex above the launch point.
            float verticalSpeed = Mathf.Sqrt(2f * gravityMagnitude * arcHeight);
            float discriminant = Mathf.Max(
                0f,
                verticalSpeed * verticalSpeed - 2f * gravityMagnitude * targetHeight
            );
            // The positive root selects the descending time at which the orb reaches the target height.
            float flightTime = (verticalSpeed + Mathf.Sqrt(discriminant)) /
                gravityMagnitude;

            if (flightTime <= 0.001f)
                return up * Mathf.Max(0f, droppedItemMinimumLaunchSpeed);

            // Projection removes vertical displacement; dividing by flight time gives horizontal velocity.
            Vector3 horizontalDisplacement = Vector3.ProjectOnPlane(displacement, up);
            velocity = horizontalDisplacement / flightTime + up * verticalSpeed;
        }

        float maximumSpeed = Mathf.Max(0.1f, droppedItemMaximumLaunchSpeed);
        float minimumSpeed = Mathf.Clamp(
            droppedItemMinimumLaunchSpeed,
            0f,
            maximumSpeed
        );
        float speed = velocity.magnitude;
        if (speed <= 0.001f)
            return Vector3.up * minimumSpeed;

        return velocity.normalized * Mathf.Clamp(speed, minimumSpeed, maximumSpeed);
    }

    // Map the item enum to its configurable orb tint; unknown values fall back to white.
    private Color GetDroppedOrbTint(SuitcaseItem.Move move)
    {
        switch (move)
        {
            case SuitcaseItem.Move.Bomb:
                return bombOrbTint;
            case SuitcaseItem.Move.Shock:
                return shockOrbTint;
            case SuitcaseItem.Move.Punch:
                return punchOrbTint;
            case SuitcaseItem.Move.Wind:
                return windOrbTint;
            default:
                return Color.white;
        }
    }

    // Apply a physics/query layer to an orb and every child renderer or collider.
    private static void SetLayerRecursively(Transform root, int layer)
    {
        root.gameObject.layer = layer;
        foreach (Transform child in root)
            SetLayerRecursively(child, layer);
    }

    // Atomically claim a dropped orb and restore its exact item reference to the original empty slot. A failed slot
    // check releases the tentative claim so cleanup or a later valid pickup can proceed.
    public bool TryRestoreDroppedItem(DroppedSuitcaseItem dropped)
    {
        if (player == null || player.IsDead || slots == null || dropped == null ||
            !droppedItems.Contains(dropped) || !dropped.TryClaim())
            return false;

        int originalSlot = dropped.OriginalSlot;
        if (originalSlot < 0 || originalSlot >= slots.Length ||
            slots[originalSlot] != null || dropped.Item == null)
        {
            dropped.ReleaseClaim();
            return false;
        }

        // Restore the exact asset reference; never clone or mutate its ScriptableObject.
        slots[originalSlot] = dropped.Item;
        droppedItems.Remove(dropped);
        return true;
    }

    // Runs the perfect-parry suitcase sequence: rise, cast, horizontal transit, collision-checked descent, delayed
    // pickup, and a final push to nearby enemies. A failed landing returns the suitcase to the player.
    private IEnumerator Flight(SuitcaseItem item, Vector3 aim, EnemyImpact attacker)
    {
        Vector3 peak = suitcase.position + Vector3.up * riseHeight;

        // Raise the suitcase before activating the ability.
        while (Vector3.Distance(suitcase.position, peak) > .01f)
        {
            suitcase.position = Vector3.MoveTowards(
                suitcase.position, peak,
                Mathf.Max(.1f, hoverSpeed) * Time.deltaTime
            );

            yield return null;
        }

        // castTime covers the airborne ability window before horizontal travel and landing begin.
        float end = Time.time + item.castTime;

        // Activate elemental abilities at the same point in the parry flight.
        if (item.move == SuitcaseItem.Move.Bomb && item.bombPrefab != null)
        {
            ActivateBomb(item, aim, attacker);
        }
        else if (item.move == SuitcaseItem.Move.Shock)
        {
            ShockHorde(item, peak, attacker);
        }
        else if (item.move == SuitcaseItem.Move.Wind)
        {
            Vector3 direction = GetWindDirection(item, aim);
            yield return StartCoroutine(WindSweep(item, peak, direction));
        }

        while (Time.time < end)
        {
            yield return null;
        }
        bool landed = false;
        int correctionAttempts = 2;
        // A small fixed retry count keeps landing correction bounded if a route becomes blocked.
        for (int attempt = 0; attempt < correctionAttempts && !landed; attempt++)
        {
            if (!TryChooseLandingPosition(aim, suitcase.position, out Vector3 landingPosition))
                break;

            Vector3 current = suitcase.position;
            Vector3 destination = new Vector3(landingPosition.x, current.y, landingPosition.z);
            // Deadline prevents a blocked or unusually slow transit from holding the suitcase airborne forever.
            float transitDeadline = Time.time +
                Vector3.Distance(current, destination) / Mathf.Max(.1f, landingCorrectionSpeed) + 2f;
            bool pathBlocked = false;

            while (Vector3.Distance(suitcase.position, destination) > .05f &&
                   Time.time < transitDeadline)
            {
                current = suitcase.position;
                Vector3 next = Vector3.MoveTowards(
                    current, destination,
                    Mathf.Max(.1f, landingCorrectionSpeed) * Time.deltaTime
                );

                if (LandingPathBlocked(current, next))
                {
                    pathBlocked = true;
                    break;
                }

                suitcase.position = next;
                yield return null;
            }

            if (pathBlocked || Time.time >= transitDeadline)
                continue;

            // Descent uses a separate timeout and a floor raycast on every step.
            float descentDeadline = Time.time +
                Mathf.Max(2f, riseHeight / Mathf.Max(.1f, fallSpeed) + 2f);
            while (Time.time < descentDeadline)
            {
                if (!TryGetLandingFloor(suitcase.position, out RaycastHit ground))
                    break;

                Vector3 groundedPosition = SuitcasePositionAt(ground.point);
                suitcase.position = Vector3.MoveTowards(
                    suitcase.position, groundedPosition,
                    Mathf.Max(.1f, fallSpeed) * Time.deltaTime
                );

                if (Vector3.Distance(suitcase.position, groundedPosition) <= .02f)
                {
                    suitcase.position = groundedPosition;
                    Grounded = true;
                    landed = true;
                    break;
                }

                yield return null;
            }
        }

        if (!landed)
        {
            Debug.LogWarning(
                "No safe suitcase landing was available; returning it to the player.",
                this
            );
            GroundCase = null;
            Grounded = false;
            Attach();
            yield break;
        }

        // Publish the landed suitcase so player pickup and enemy clearance can observe the shared state.
        GroundCase = this;
        pickupAvailableAt = Time.time + Mathf.Max(0f, landingPickupDelay);
        foreach (var enemy in Nearby(suitcase.position,clearanceRadius))
            enemy.Blast(suitcase.position,landingPush);
    }

    // Search a bounded set of directions and distances for a floor-supported, clear landing point. When the player has
    // a NavMesh point, also require a complete path to the candidate.
    private bool TryChooseLandingPosition(
        Vector3 preferredDirection, Vector3 startPosition, out Vector3 landingPosition)
    {
        landingPosition = default;
        int attempts = Mathf.Max(1, landingSearchAttempts);
        float minimumDistance = Mathf.Max(.1f, minimumLandingDistance);
        float maximumDistance = Mathf.Max(minimumDistance, maximumLandingDistance);

        Vector3 direction = Vector3.ProjectOnPlane(preferredDirection, Vector3.up);
        if (direction.sqrMagnitude < .001f)
            direction = Vector3.ProjectOnPlane(transform.forward, Vector3.up);
        if (direction.sqrMagnitude < .001f)
            direction = Vector3.forward;
        direction.Normalize();

        bool hasNavMeshStart = TryGetPlayerNavMeshPoint(out NavMeshHit navMeshStart);
        NavMeshQueryFilter filter = new NavMeshQueryFilter
        {
            agentTypeID = landingNavMeshAgentTypeId,
            areaMask = NavMesh.AllAreas
        };

        for (int attempt = 0; attempt < attempts; attempt++)
        {
            // Alternate around the circle instead of repeatedly testing adjacent points in one direction.
            float angle = 0f;
            if (attempt > 0)
            {
                int ring = (attempt + 1) / 2;
                float sign = attempt % 2 == 1 ? 1f : -1f;
                angle = sign * ring * (360f / attempts);
            }

            // Cycle through middle, inner, and outer distances to respect the configured landing annulus.
            float distanceFraction = attempt % 3 == 0 ? .5f : attempt % 3 == 1 ? 0f : 1f;
            float distance = Mathf.Lerp(minimumDistance, maximumDistance, distanceFraction);
            // AngleAxis rotates the normalized preferred direction around world-up to generate radial candidates.
            Vector3 candidate = transform.position +
                Quaternion.AngleAxis(angle, Vector3.up) * direction * distance;
            candidate.y = transform.position.y;

            if (!TryGetLandingFloor(candidate, out RaycastHit ground))
                continue;

            Vector3 rootPosition = SuitcasePositionAt(ground.point);
            // Measure horizontal distance only; vertical floor variation must not change the landing radius.
            float playerDistance = Vector3.ProjectOnPlane(
                rootPosition - transform.position, Vector3.up
            ).magnitude;
            if (playerDistance < minimumDistance - .05f ||
                playerDistance > maximumDistance + .05f)
                continue;

            if (!LandingVolumeIsClear(rootPosition) ||
                !LandingPathIsClear(startPosition, rootPosition))
                continue;

            if (hasNavMeshStart)
            {
                if (!NavMesh.SamplePosition(
                        ground.point, out NavMeshHit navMeshEnd,
                        landingNavMeshSampleRadius, filter) ||
                    Vector3.Distance(navMeshEnd.position, ground.point) >
                        landingNavMeshSampleRadius ||
                    Mathf.Abs(navMeshEnd.position.y - ground.point.y) > .5f ||
                    !NavMesh.CalculatePath(
                        navMeshStart.position, navMeshEnd.position, filter, landingPath) ||
                    landingPath.status != NavMeshPathStatus.PathComplete)
                    continue;
            }

            landingPosition = rootPosition;
            return true;
        }

        return false;
    }

    // Sample the player's floor-level position to anchor complete-path validation for landing candidates.
    private bool TryGetPlayerNavMeshPoint(out NavMeshHit point)
    {
        CharacterController controller = GetComponent<CharacterController>();
        Vector3 origin = controller != null ? controller.bounds.center : transform.position;
        if (controller != null)
            origin.y = controller.bounds.min.y;

        NavMeshQueryFilter filter = new NavMeshQueryFilter
        {
            agentTypeID = landingNavMeshAgentTypeId,
            areaMask = NavMesh.AllAreas
        };
        return NavMesh.SamplePosition(
            origin, out point, landingNavMeshSampleRadius, filter
        );
    }

    // Raycast down on the configured floor layers to locate the physical surface beneath a candidate.
    private bool TryGetLandingFloor(Vector3 position, out RaycastHit ground)
    {
        float rayHeight = Mathf.Max(3f, riseHeight + 2f);
        Vector3 origin = new Vector3(position.x, transform.position.y + rayHeight, position.z);
        return Physics.Raycast(
            origin, Vector3.down, out ground, 100f, floor, QueryTriggerInteraction.Ignore
        );
    }

    // Convert a floor contact point into the suitcase root position that leaves its rotated BoxCollider just above
    // ground. Dot products project each rotated box axis onto world-up to calculate its vertical half-height.
    private Vector3 SuitcasePositionAt(Vector3 floorPoint)
    {
        Vector3 centerOffset = guard.transform.TransformPoint(guard.center) - suitcase.position;
        Vector3 halfExtents = GuardHalfExtents();
        Quaternion rotation = guard.transform.rotation;
        // Sum each box half-extent weighted by how much its rotated axis points vertically.
        float halfHeight =
            Mathf.Abs(Vector3.Dot(rotation * Vector3.right, Vector3.up)) * halfExtents.x +
            Mathf.Abs(Vector3.Dot(rotation * Vector3.up, Vector3.up)) * halfExtents.y +
            Mathf.Abs(Vector3.Dot(rotation * Vector3.forward, Vector3.up)) * halfExtents.z;
        return floorPoint + Vector3.up * (halfHeight - centerOffset.y + .03f);
    }

    // Reject landing positions whose suitcase box overlaps walls or other non-enemy solid objects.
    private bool LandingVolumeIsClear(Vector3 rootPosition)
    {
        Vector3 centerOffset = guard.transform.TransformPoint(guard.center) - suitcase.position;
        Vector3 halfExtents = GuardHalfExtents() * .95f;
        Vector3 center = rootPosition + centerOffset;
        int ignoredLayers = enemies.value | (1 << gameObject.layer);
        int obstacleMask = ~ignoredLayers;

        foreach (Collider overlap in Physics.OverlapBox(
                     center, halfExtents, guard.transform.rotation,
                     obstacleMask, QueryTriggerInteraction.Ignore))
        {
            if (overlap == guard || overlap.transform == suitcase ||
                overlap.transform.IsChildOf(suitcase) ||
                overlap.transform == transform || overlap.transform.IsChildOf(transform))
                continue;

            return false;
        }

        return true;
    }

    // Scale the guard box's local half-size into world-space half-extents.
    private Vector3 GuardHalfExtents()
    {
        Vector3 scale = guard.transform.lossyScale;
        return Vector3.Scale(
            guard.size * .5f,
            new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z))
        );
    }

    // Approximate the box's horizontal footprint with a conservative sphere-cast radius.
    private float LandingSweepRadius()
    {
        Vector3 halfExtents = GuardHalfExtents();
        return Mathf.Max(.1f, Mathf.Sqrt(
            halfExtents.x * halfExtents.x + halfExtents.z * halfExtents.z
        ) * .8f);
    }

    // Check the full horizontal suitcase route for intervening obstacles before selecting a landing point.
    private bool LandingPathIsClear(Vector3 startPosition, Vector3 landingPosition)
    {
        Vector3 centerOffset = guard.transform.TransformPoint(guard.center) - suitcase.position;
        Vector3 start = startPosition + centerOffset;
        Vector3 end = new Vector3(landingPosition.x, startPosition.y, landingPosition.z) +
            centerOffset;
        Vector3 delta = end - start;
        float distance = delta.magnitude;
        if (distance <= .05f)
            return true;

        int obstacleMask = ~(enemies.value | (1 << gameObject.layer));
        return !Physics.SphereCast(
            start, LandingSweepRadius(), delta / distance, out _, distance,
            obstacleMask, QueryTriggerInteraction.Ignore
        );
    }

    // Check each short horizontal correction step so the moving suitcase cannot pass through a wall.
    private bool LandingPathBlocked(Vector3 from, Vector3 to)
    {
        Vector3 centerOffset = guard.transform.TransformPoint(guard.center) - suitcase.position;
        Vector3 start = from + centerOffset;
        Vector3 delta = (to + centerOffset) - start;
        float distance = delta.magnitude;
        if (distance <= .001f)
            return false;

        int obstacleMask = ~(enemies.value | (1 << gameObject.layer));
        return Physics.SphereCast(
            start, LandingSweepRadius(), delta / distance, out _, distance,
            obstacleMask, QueryTriggerInteraction.Ignore
        );
    }
    // Ability activation
    // Route a non-perfect guard contact to the selected element's held-block ability.
    private void ActivateHeldAbility(SuitcaseItem item, EnemyImpact attacker)
    {
        // One dispatch point keeps all held-block elemental effects in the combat controller.
        switch (item.move)
        {
            case SuitcaseItem.Move.Bomb:
                BlockBlast(item);
                break;
            case SuitcaseItem.Move.Shock:
                ShowShockArc(guard.bounds.center, attacker.BodyCenter);
                attacker.ShockHit(item.heldShockDamage, item.shockStunSeconds);
                break;
            case SuitcaseItem.Move.Wind:
                ApplyHeldGust(item);
                break;
            case SuitcaseItem.Move.Punch:
                ApplyPunch(item, false);
                break;
        }
    }

    // Bomb

    // Push enemies in the held Bomb's forward cone and recoil the player away from that guard direction.
    private void BlockBlast(SuitcaseItem item)
    {
        // The suitcase sits in front of the player when guarding.
        // Use that direction so the cone follows the actual guard facing.
        Vector3 forward = Vector3.ProjectOnPlane(
            suitcase.position - transform.position, Vector3.up
        ).normalized;

        if (forward.sqrMagnitude < 0.001f)
            forward = transform.forward;

        Vector3 origin = guard.bounds.center;

        foreach (EnemyImpact enemy in Nearby(origin, item.blockRange))
        {
            Vector3 offset = Vector3.ProjectOnPlane(
                enemy.transform.position - origin, Vector3.up
            );

            // Vector3.Angle returns the smaller angle between the guard direction and enemy offset.
            if (Vector3.Angle(forward, offset) <= item.blockHalfAngle)
                enemy.Blast(transform.position, item.blockEnemyPush, item.heldBombDamage);
        }

        player.ApplyRecoil(-forward * item.blockPlayerRecoil);
    }

    // Bomb projectile activation and stateless blast resolution.
    // Spawn the configured projectile from the muzzle (or suitcase fallback), aim at the parrying enemy's current body
    // centre, and hand projectile-specific state to SuitcaseBomb.Fire.
    private void ActivateBomb(SuitcaseItem item, Vector3 aim, EnemyImpact attacker)
    {
        Debug.Log("BOMB: Firing projectile");
        Vector3 muzzle = bombMuzzle != null ? bombMuzzle.position : suitcase.position;
        Vector3 direction = aim;

        // Aim at the parrying enemy's current body centre when it is still present.
        if (attacker != null && attacker.gameObject.activeInHierarchy)
            direction = attacker.BodyCenter - muzzle;

        if (direction.sqrMagnitude < 0.001f)
            direction = suitcase.forward;

        SuitcaseBomb bomb = Instantiate(
            item.bombPrefab,
            muzzle,
            Quaternion.LookRotation(direction)
        );
        bomb.Fire(item, enemies, attacker, direction);
    }

    // Resolve a Bomb collision without reading player or suitcase state, so the blast still works after reattachment.
    public static void ResolveBombExplosion(
        SuitcaseItem item,
        LayerMask enemyLayers,
        EnemyImpact directTarget,
        Vector3 center,
        Vector3 shotDirection)
    {
        if (item == null)
            return;

        // Gather unique splash targets before a direct hit can defeat or disable its enemy.
        // The HashSet collapses multiple colliders belonging to the same enemy into one damage application.
        var nearby = new HashSet<EnemyImpact>();
        foreach (Collider col in Physics.OverlapSphere(
            center, item.range, enemyLayers, QueryTriggerInteraction.Collide))
        {
            EnemyImpact enemy = col.GetComponentInParent<EnemyImpact>();
            if (enemy != null && enemy != directTarget)
                nearby.Add(enemy);
        }

        if (directTarget != null)
            ApplyBombImpact(item, directTarget, center, shotDirection, true);

        foreach (EnemyImpact enemy in nearby)
            ApplyBombImpact(item, enemy, center, shotDirection, false);
    }

    // Apply one Bomb hit through EnemyImpact.ApplyImpact; direct hits use full damage and triple launch magnitude.
    // Splash hits use the item's damage fraction and normal magnitude.
    public static void ApplyBombImpact(
        SuitcaseItem item,
        EnemyImpact enemy,
        Vector3 center,
        Vector3 shotDirection,
        bool directHit)
    {
        if (item == null || enemy == null)
            return;

        float damage = directHit
            ? item.damage
            : item.damage * item.splashDamageFraction;
        float magnitude = item.explosionMagnitude * (directHit ? 3f : 1f);
        // Project onto the ground plane so the outward direction is horizontal before adding a controlled lift.
        Vector3 away = Vector3.ProjectOnPlane(enemy.BodyCenter - center, Vector3.up);

        if (away.sqrMagnitude < 0.001f)
            away = Vector3.ProjectOnPlane(shotDirection, Vector3.up);

        if (away.sqrMagnitude < 0.001f)
            away = Vector3.forward;

        // The upward component helps blast-impacted cubes tumble through the horde.
        Vector3 launchDirection = (away.normalized + Vector3.up * 0.35f).normalized;
        enemy.ApplyImpact(damage, launchDirection * magnitude, item.bombAngularImpulse);
    }

    // Shared targeting and impact helpers
    // Return the normalized horizontal direction from the player toward the guarded suitcase.
    private Vector3 GuardForward()
    {
        Vector3 forward = Vector3.ProjectOnPlane(
            suitcase.position - transform.position, Vector3.up
        );
        if (forward.sqrMagnitude < 0.001f)
            forward = transform.forward;
        return forward.normalized;
    }

    // Query enemies around an origin, remove duplicate colliders, and sort closest-first.
    private List<EnemyImpact> Nearby(Vector3 origin, float radius)
    {
        var found = new List<EnemyImpact>();
        foreach (Collider col in Physics.OverlapSphere(origin, radius, enemies))
        {
            var enemy = col.GetComponentInParent<EnemyImpact>();
            if (enemy && !found.Contains(enemy))
                found.Add(enemy);
        }
        found.Sort((a, b) => (a.transform.position - origin).sqrMagnitude.CompareTo(
            (b.transform.position - origin).sqrMagnitude
        ));
        return found;
    }

    // Shock
    // Select a randomized proportion of the attacker's living horde, or nearby enemies if the attacker has no horde,
    // then apply Shock damage and stun while drawing a short arc to each target.
    private void ShockHorde(SuitcaseItem item, Vector3 origin, EnemyImpact attacker)
    {
        var candidates = new List<EnemyImpact>();
        EnemyTestSwing attackSource = attacker != null ? attacker.GetComponent<EnemyTestSwing>() : null;
        if (attackSource != null && attackSource.Horde != null)
            attackSource.Horde.GetLivingMembers(candidates);
        else
            candidates = Nearby(origin, item.range);

        // Fisher-Yates shuffle gives each horde member an equal chance to fall inside the selected prefix.
        for (int i = candidates.Count - 1; i > 0; i--)
        {
            int swapIndex = UnityEngine.Random.Range(0, i + 1);
            EnemyImpact swap = candidates[i];
            candidates[i] = candidates[swapIndex];
            candidates[swapIndex] = swap;
        }

        int targetCount = Mathf.CeilToInt(
            candidates.Count * Mathf.Clamp01(item.shockTargetProportion)
        );
        targetCount = Mathf.Clamp(targetCount, 0, candidates.Count);
        for (int i = 0; i < targetCount; i++)
        {
            EnemyImpact enemy = candidates[i];
            if (enemy == null || !enemy.gameObject.activeInHierarchy)
                continue;

            ShowShockArc(origin, enemy.BodyCenter);
            enemy.ShockHit(item.damage, item.shockStunSeconds);
        }
    }

    // Create a short, jittered LineRenderer between two world points for visible Shock feedback.
    private void ShowShockArc(Vector3 from, Vector3 to)
    {
        if (shockArcMaterial == null)
        {
            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null)
            {
                Debug.LogWarning("Shock arc visual unavailable: Sprites/Default shader was not found.", this);
                return;
            }

            shockArcMaterial = new Material(shader);
        }

        GameObject arcObject = new GameObject("Shock Arc");
        LineRenderer line = arcObject.AddComponent<LineRenderer>();
        line.useWorldSpace = true;
        line.positionCount = 5;
        line.widthMultiplier = 0.04f;
        line.numCapVertices = 2;
        line.sharedMaterial = shockArcMaterial;
        line.startColor = new Color(0.35f, 0.85f, 1f, 1f);
        line.endColor = new Color(0.8f, 0.95f, 1f, 0.8f);

        Vector3 direction = to - from;
        // Cross products find a sideways axis for the small intermediate arc offsets.
        Vector3 side = Vector3.Cross(direction.normalized, Vector3.up);
        if (side.sqrMagnitude < 0.001f)
            side = Vector3.Cross(direction.normalized, Vector3.right);
        side.Normalize();

        for (int i = 0; i < line.positionCount; i++)
        {
            float progress = i / (float)(line.positionCount - 1);
            Vector3 point = Vector3.Lerp(from, to, progress);
            if (i > 0 && i < line.positionCount - 1)
                point += side * UnityEngine.Random.Range(-0.2f, 0.2f) +
                    Vector3.up * UnityEngine.Random.Range(-0.15f, 0.15f);
            line.SetPosition(i, point);
        }

        Destroy(arcObject, 0.18f);
    }

    // Wind
    // Apply a held-block gust to enemies inside the forward rectangular range and give each one an impulse.
    private void ApplyHeldGust(SuitcaseItem item)
    {
        Vector3 forward = GuardForward();
        Vector3 origin = guard.bounds.center;
        float range = Mathf.Max(0.1f, item.heldGustRange);
        float halfWidth = Mathf.Max(0.1f, item.heldGustHalfWidth);

        foreach (EnemyImpact enemy in Nearby(origin, range))
        {
            Vector3 offset = Vector3.ProjectOnPlane(enemy.BodyCenter - origin, Vector3.up);
            float forwardDistance = Vector3.Dot(offset, forward);
            Vector3 lateral = offset - forward * forwardDistance;
            if (forwardDistance < 0f || forwardDistance > range ||
                lateral.magnitude > halfWidth)
                continue;

            Vector3 impulse = forward * item.heldGustKnockback +
                Vector3.up * (item.heldGustKnockback * 0.25f);
            enemy.ApplyImpact(item.heldGustDamage, impulse, item.abilityAngularImpulse);
        }
    }

    // Rotate the asset's local travel direction into the parry aim's horizontal world orientation.
    private Vector3 GetWindDirection(SuitcaseItem item, Vector3 aim)
    {
        Vector3 forward = Vector3.ProjectOnPlane(aim, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = GuardForward();
        // A look rotation forms the local-to-world basis used to interpret the configured direction vector.
        Quaternion orientation = Quaternion.LookRotation(forward.normalized, Vector3.up);
        Vector3 direction = Vector3.ProjectOnPlane(
            orientation * item.windTravelDirection, Vector3.up
        );
        return direction.sqrMagnitude > 0.001f
            ? direction.normalized
            : forward.normalized;
    }

    // Move a circular damage query along the Wind path over time. A per-sweep HashSet prevents repeat hits as
    // consecutive query volumes overlap the same enemy.
    private IEnumerator WindSweep(SuitcaseItem item, Vector3 origin, Vector3 direction)
    {
        float distance = Mathf.Max(0.1f, item.windTravelDistance);
        float speed = Mathf.Max(0.1f, item.windTravelSpeed);
        float radius = Mathf.Max(0.1f, item.windSliceRadius);
        float travelled = 0f;
        var hit = new HashSet<EnemyImpact>();

        while (true)
        {
            Vector3 center = origin + direction * travelled;
            foreach (EnemyImpact enemy in Nearby(center, radius))
            {
                if (!hit.Add(enemy))
                    continue;

                Vector3 impulse = direction * item.windKnockback +
                    Vector3.up * (item.windKnockback * 0.25f);
                enemy.ApplyImpact(item.damage, impulse, item.abilityAngularImpulse);
            }

            if (travelled >= distance)
                break;

            yield return null;
            travelled = Mathf.Min(distance, travelled + speed * Time.deltaTime);
        }
    }

    // Punch
    // Query the selected held/perfect Punch box and apply damage once to each contacted enemy.
    // The returned set lets perfect-parry handling stagger an attacker that missed the hitbox.
    private HashSet<EnemyImpact> ApplyPunch(SuitcaseItem item, bool perfect)
    {
        Vector3 size = perfect
            ? item.perfectPunchHitboxSize
            : item.heldPunchHitboxSize;
        size = new Vector3(
            Mathf.Max(0.01f, Mathf.Abs(size.x)),
            Mathf.Max(0.01f, Mathf.Abs(size.y)),
            Mathf.Max(0.01f, Mathf.Abs(size.z))
        );

        Vector3 forward = GuardForward();
        Quaternion rotation = Quaternion.LookRotation(forward, Vector3.up);
        Vector3 origin = guard.bounds.center;
        // Place the box center half its depth ahead of the guard; its quaternion aligns the box with facing.
        Vector3 center = origin + forward * (size.z * 0.5f);
        var hit = new HashSet<EnemyImpact>();

        foreach (Collider contact in Physics.OverlapBox(
                     center, size * 0.5f, rotation, enemies,
                     QueryTriggerInteraction.Collide))
        {
            EnemyImpact enemy = contact.GetComponentInParent<EnemyImpact>();
            if (enemy == null || !hit.Add(enemy))
                continue;

            float damage = perfect ? item.perfectPunchDamage : item.heldPunchDamage;
            float force = perfect ? item.perfectPunchForce : item.heldPunchForce;
            Vector3 away = Vector3.ProjectOnPlane(
                enemy.BodyCenter - center, Vector3.up
            );
            if (away.sqrMagnitude < 0.001f)
                away = forward;

            Vector3 impulse = away.normalized * force +
                Vector3.up * (force * 0.25f);
            enemy.ApplyImpact(damage, impulse, item.abilityAngularImpulse);
        }

        return hit;
    }

    // Release the runtime-created Shock arc material when this combat controller is destroyed.
    private void OnDestroy()
    {
        if (shockArcMaterial != null)
            Destroy(shockArcMaterial);
    }

}
