using System.Collections.Generic;
using UnityEngine;

// Runtime world object for one lost suitcase item. It begins as a ballistic, damaging ejection, then becomes a
// pickup that asks SuitcaseCombat to restore the original item reference to its original slot.
[RequireComponent(typeof(Rigidbody), typeof(SphereCollider))]
public class DroppedSuitcaseItem : MonoBehaviour
{
    // Keep the orb recoverable without letting repeated bounces farm damage.
    private readonly HashSet<EnemyImpact> damagedEnemies = new HashSet<EnemyImpact>();
    private SuitcaseCombat owner;
    private PlayerMovement player;
    private SuitcaseItem item;
    private Rigidbody body;
    private SphereCollider sphereCollider;
    private MeshRenderer orbRenderer;
    private SpriteRenderer iconRenderer;
    private Camera gameplayCamera;
    private PhysicsMaterial bounceMaterial;
    private LayerMask enemyLayers;
    private LayerMask floorLayers;
    private float pickupAt;
    private float pickupRadius;
    private float minimumImpactSpeed;
    private float enemyDamage;
    private float enemyKnockback;
    private float pickupDelayAfterEjection;
    private float playerCollisionIgnoreUntil;
    private Collider[] playerColliders;
    private bool claimed;
    private bool isEjecting;
    private bool ignoringPlayerCollisions;

    public SuitcaseItem Item => item;
    public int OriginalSlot { get; private set; }

    // Cache required physics and renderer components before item-specific data is passed to Initialize.
    private void Awake()
    {
        body = GetComponent<Rigidbody>();
        sphereCollider = GetComponent<SphereCollider>();
        orbRenderer = GetComponent<MeshRenderer>();
        if (orbRenderer == null)
        {
            MeshRenderer[] renderers = GetComponentsInChildren<MeshRenderer>(true);
            if (renderers.Length > 0)
                orbRenderer = renderers[0];
        }

        iconRenderer = GetComponentInChildren<SpriteRenderer>(true);
    }

    // Configure the inventory data, ballistic physics and glass/icon visuals for this dropped item.
    // Inputs cover its owner, original slot, collision layers, pickup/impact settings, launch and visual assets.
    // Return false for invalid setup; true means the orb is ready to launch.
    public bool Initialize(
        SuitcaseCombat suitcaseCombat,
        PlayerMovement playerWalk,
        SuitcaseItem droppedItem,
        int originalSlot,
        LayerMask enemies,
        LayerMask floors,
        float pickupDelay,
        float pickupDistance,
        float impactSpeed,
        float impactDamage,
        float impactKnockback,
        float bounce,
        Vector3 launchVelocity,
        Material glassMaterial,
        Color tint,
        float glassOpacity,
        float glassSmoothness,
        Sprite icon,
        float iconDiameterFraction,
        Collider[] collidersToIgnore,
        float collisionIgnoreDuration)
    {
        // Validate before setting up physics or creating per-instance render state.
        if (suitcaseCombat == null || playerWalk == null || droppedItem == null ||
            body == null || sphereCollider == null || orbRenderer == null ||
            glassMaterial == null || icon == null)
        {
            Debug.LogError(
                "DroppedSuitcaseItem requires an owner, player, item, Rigidbody, SphereCollider, mesh Renderer, glass material, and icon.",
                this
            );
            return false;
        }

        owner = suitcaseCombat;
        player = playerWalk;
        item = droppedItem;
        OriginalSlot = originalSlot;
        enemyLayers = enemies;
        floorLayers = floors;
        pickupDelayAfterEjection = Mathf.Max(0f, pickupDelay);
        // Retrieval cannot begin during flight; TransitionToRetrievable starts the real pickup timer.
        pickupAt = float.PositiveInfinity;
        pickupRadius = Mathf.Max(0f, pickupDistance);
        minimumImpactSpeed = Mathf.Max(0f, impactSpeed);
        enemyDamage = Mathf.Max(0f, impactDamage);
        enemyKnockback = Mathf.Max(0f, impactKnockback);
        playerColliders = collidersToIgnore;
        playerCollisionIgnoreUntil = Time.time + Mathf.Max(0f, collisionIgnoreDuration);
        isEjecting = true;

        // A unit sphere has radius 0.5, so the root transform scale defines the orb's physical diameter.
        sphereCollider.center = Vector3.zero;
        sphereCollider.radius = 0.5f;
        sphereCollider.isTrigger = false;
        bounceMaterial = new PhysicsMaterial($"{item.move} dropped item bounce")
        {
            bounciness = Mathf.Clamp01(bounce),
            bounceCombine = PhysicsMaterialCombine.Maximum,
            staticFriction = 0.2f,
            dynamicFriction = 0.2f,
            frictionCombine = PhysicsMaterialCombine.Minimum
        };
        sphereCollider.sharedMaterial = bounceMaterial;

        body.isKinematic = false;
        body.useGravity = true;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        // The Rigidbody uses real gravity and collision response after this one-time launch velocity is assigned.
        body.linearVelocity = launchVelocity;
        SetPlayerCollisionsIgnored(true);

        orbRenderer.sharedMaterial = glassMaterial;
        // Per-renderer overrides keep all orbs on the shared glass material.
        var properties = new MaterialPropertyBlock();
        orbRenderer.GetPropertyBlock(properties);
        tint.a = Mathf.Clamp01(glassOpacity);
        properties.SetColor("_BaseColor", tint);
        properties.SetColor("_Color", tint);
        properties.SetFloat("_Smoothness", Mathf.Clamp01(glassSmoothness));
        orbRenderer.SetPropertyBlock(properties);

        if (iconRenderer == null)
        {
            GameObject iconObject = new GameObject("Elemental Icon");
            iconObject.transform.SetParent(transform, false);
            iconRenderer = iconObject.AddComponent<SpriteRenderer>();
        }

        iconRenderer.sprite = icon;
        iconRenderer.color = Color.white;
        iconRenderer.transform.localPosition = Vector3.zero;
        iconRenderer.transform.localRotation = Quaternion.identity;
        iconRenderer.sortingOrder = orbRenderer.sortingOrder + 1;

        // Divide by the sprite's longest bound to fit it uniformly without distorting its aspect ratio.
        float spriteDiameter = Mathf.Max(icon.bounds.size.x, icon.bounds.size.y);
        if (spriteDiameter <= 0f)
        {
            Debug.LogError($"The {item.move} orb icon has no usable sprite bounds.", this);
            return false;
        }

        iconRenderer.transform.localScale =
            Vector3.one * (Mathf.Clamp01(iconDiameterFraction) / spriteDiameter);
        gameplayCamera = Camera.main;
        return true;
    }

    // Face the internal sprite toward the gameplay camera after physics rotates the orb.
    private void LateUpdate()
    {
        if (iconRenderer == null)
            return;

        if (gameplayCamera == null)
            gameplayCamera = Camera.main;

        // Assigning world rotation keeps the sprite upright even while the Rigidbody sphere tumbles.
        iconRenderer.transform.rotation = gameplayCamera != null
            ? gameplayCamera.transform.rotation
            : Quaternion.identity;
    }

    // Ends temporary player-collision suppression, then permits pickup only after ejection and the delay have ended.
    // SuitcaseCombat remains the authority that validates and restores the original inventory slot.
    private void Update()
    {
        if (ignoringPlayerCollisions && Time.time >= playerCollisionIgnoreUntil)
            SetPlayerCollisionsIgnored(false);

        if (claimed || isEjecting || Time.time < pickupAt || owner == null || player == null ||
            !owner.isActiveAndEnabled || !player.isActiveAndEnabled || player.IsDead)
            return;

        // Compare squared distance with squared radius to avoid calculating a square root every frame.
        if ((player.transform.position - transform.position).sqrMagnitude <= pickupRadius * pickupRadius &&
            owner.TryRestoreDroppedItem(this))
            Destroy(gameObject);
    }

    // During ejection, transitions on the first living-enemy hit or floor landing and applies qualifying damage once.
    // Later bounces occur in retrieval state and cannot repeat this orb's impact damage.
    private void OnCollisionEnter(Collision collision)
    {
        if (claimed || !isEjecting)
            return;

        if ((enemyLayers.value & (1 << collision.collider.gameObject.layer)) != 0)
        {
            EnemyImpact enemy = collision.collider.GetComponentInParent<EnemyImpact>();
            if (enemy != null && enemy.isActiveAndEnabled &&
                enemy.gameObject.activeInHierarchy && !enemy.IsDefeated)
            {
                TransitionToRetrievable();
                // Relative speed excludes the orb's own resting contact from becoming a fresh hit.
                if (collision.relativeVelocity.magnitude >= minimumImpactSpeed &&
                    damagedEnemies.Add(enemy))
                {
                    Vector3 outward = Vector3.ProjectOnPlane(
                        enemy.BodyCenter - transform.position, Vector3.up
                    );
                    if (outward.sqrMagnitude < 0.001f)
                        outward = Vector3.ProjectOnPlane(body.linearVelocity, Vector3.up);
                    if (outward.sqrMagnitude < 0.001f)
                        outward = Vector3.forward;

                    // Normalize outward direction, add a small upward share, then scale to the configured impulse.
                    Vector3 impulse =
                        (outward.normalized + Vector3.up * 0.35f).normalized * enemyKnockback;
                    enemy.ApplyImpact(enemyDamage, impulse);
                }

                return;
            }
        }

        if (IsGroundContact(collision))
            TransitionToRetrievable();
    }

    // End the ballistic state, begin the pickup delay, and restore collision with the player.
    private void TransitionToRetrievable()
    {
        if (!isEjecting)
            return;

        isEjecting = false;
        pickupAt = Time.time + pickupDelayAfterEjection;
        SetPlayerCollisionsIgnored(false);
    }

    // Accept only configured floor layers and upward-facing contacts, not walls or undersides.
    private bool IsGroundContact(Collision collision)
    {
        if (collision.contactCount == 0 ||
            (floorLayers.value & (1 << collision.collider.gameObject.layer)) == 0)
            return false;

        return collision.GetContact(0).normal.y > 0.5f;
    }

    // Toggle collision for each player collider as a per-pair exception without changing global layer collision rules.
    private void SetPlayerCollisionsIgnored(bool ignored)
    {
        if (sphereCollider == null || playerColliders == null)
            return;

        foreach (Collider playerCollider in playerColliders)
        {
            if (playerCollider == null || playerCollider == sphereCollider ||
                !playerCollider.enabled || !playerCollider.gameObject.activeInHierarchy)
                continue;

            Physics.IgnoreCollision(sphereCollider, playerCollider, ignored);
        }

        ignoringPlayerCollisions = ignored;
    }

    // Reserve this orb for one pickup or cleanup path so duplicate retrieval cannot occur.
    // Returns: False if another path has already claimed the orb.
    public bool TryClaim()
    {
        if (claimed)
            return false;

        claimed = true;
        return true;
    }

    // Undo a tentative reservation if the original inventory slot cannot accept the item.
    public void ReleaseClaim()
    {
        claimed = false;
    }

    // Permanently mark the orb claimed before destruction or scene cleanup.
    public void Claim()
    {
        claimed = true;
    }

    // Restore ignored collision pairs and release the runtime-created physics material.
    private void OnDestroy()
    {
        SetPlayerCollisionsIgnored(false);
        if (sphereCollider != null && sphereCollider.sharedMaterial == bounceMaterial)
            sphereCollider.sharedMaterial = null;
        if (bounceMaterial != null)
            Destroy(bounceMaterial);
    }
}
