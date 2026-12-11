using UnityEngine;

// Runtime component for one spawned Bomb projectile. It owns projectile physics, homing, collision and visuals,
// then hands enemy damage to the static resolver in SuitcaseCombat.
[RequireComponent(typeof(Rigidbody), typeof(SphereCollider))]
public class SuitcaseBomb : MonoBehaviour
{
    // The effect is instantiated at the collision point; lifetime bounds shots that never hit anything.
    [SerializeField] private GameObject explosionEffect;
    [SerializeField, Min(0.1f)] private float lifetime = 5f;

    private SuitcaseItem item;
    private LayerMask enemyLayers;
    private EnemyImpact homingTarget;
    private Rigidbody body;
    private Vector3 shotDirection;
    private float homingEndsAt;
    private bool fired;
    private bool exploded;

    // Cache the required Rigidbody once so physics callbacks do not repeatedly search components.
    private void Awake()
    {
        body = GetComponent<Rigidbody>();
    }

    // Initialize this projectile once, save its targeting data, and set its initial Rigidbody velocity.
    // Gravity stays off so limited homing can change direction without slowing the Bomb.
    public void Fire(
        SuitcaseItem bombItem,
        LayerMask enemies,
        EnemyImpact target,
        Vector3 direction)
    {
        // A prefab or caller error must not launch the same projectile more than once.
        if (fired)
        {
            Debug.LogError("A SuitcaseBomb can only be fired once.", this);
            return;
        }

        if (bombItem == null)
        {
            Debug.LogError("SuitcaseBomb.Fire requires an item.", this);
            return;
        }

        // Store the inputs because the projectile may outlive or become separated from the suitcase.
        fired = true;
        item = bombItem;
        enemyLayers = enemies;
        homingTarget = target;
        shotDirection = direction.sqrMagnitude > 0.001f
            ? direction.normalized
            : transform.forward;
        body.isKinematic = false;
        body.useGravity = false;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        // Set velocity in metres per second; continuous detection helps avoid tunnelling at this speed.
        body.linearVelocity = shotDirection * item.projectileSpeed;
        homingEndsAt = Time.time + Mathf.Max(0f, item.bombHomingDuration);

        // Clean up a shot that leaves the arena.
        Destroy(gameObject, lifetime);
    }

    // Applies a bounded turn toward the original target during the configured homing interval. The per-step angular
    // limit converts degrees per second to radians for Vector3.RotateTowards.
    private void FixedUpdate()
    {
        // Stop homing after impact, target loss, timeout, or a zero configured turn rate.
        if (!fired || exploded || homingTarget == null ||
            !homingTarget.gameObject.activeInHierarchy ||
            Time.time >= homingEndsAt || item.bombHomingTurnRate <= 0f)
            return;

        Vector3 velocity = body.linearVelocity;
        Vector3 toTarget = homingTarget.BodyCenter - body.position;
        if (velocity.sqrMagnitude <= 0.001f || toTarget.sqrMagnitude <= 0.001f)
            return;

        // Rotate the velocity direction by at most turn-rate × fixed timestep, preserving its magnitude.
        Vector3 direction = Vector3.RotateTowards(
            velocity.normalized,
            toTarget.normalized,
            item.bombHomingTurnRate * Mathf.Deg2Rad * Time.fixedDeltaTime,
            0f
        );
        body.linearVelocity = direction * velocity.magnitude;
    }

    // Handles the first physical collision, forwards the impact point and direct enemy to SuitcaseCombat, creates the
    // optional visual effect, and destroys this one-shot projectile.
    private void OnCollisionEnter(Collision collision)
    {
        // The guard handles duplicate callbacks and collisions before Fire has initialized the projectile.
        if (!fired || exploded || item == null)
            return;

        // Mark exploded before calling combat logic so any re-entrant collision cannot apply damage twice.
        exploded = true;
        Vector3 center = collision.GetContact(0).point;
        EnemyImpact directTarget =
            collision.collider.GetComponentInParent<EnemyImpact>();

        // Resolve gameplay damage centrally while keeping collision and visuals on this projectile.
        // Damage and knockback stay centralized even when no suitcase is held or grounded.
        SuitcaseCombat.ResolveBombExplosion(
            item, enemyLayers, directTarget, center, shotDirection
        );

        if (explosionEffect != null)
            Instantiate(explosionEffect, center, Quaternion.identity);

        Destroy(gameObject);
    }
}