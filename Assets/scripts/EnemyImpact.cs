using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

// Owns enemy health, impact damage, stun, Rigidbody knockdown, and safe recovery. EnemyTestSwing and EnemyStrafe
// provide controlled combat movement; this component suspends them during tumbling, then restores only
// components that were active before the impact.
[RequireComponent(typeof(Rigidbody), typeof(CharacterController))]
public class EnemyImpact : MonoBehaviour
{
    // Health and floor mask drive defeat and grounded recovery; chain values bound secondary enemy collisions.
    public float health = 100f;
    public float MaximumHealth { get; private set; }
    public float CurrentHealth => Mathf.Max(0f, health);
    public event System.Action<float, float> HealthChanged;

    // The top of the current physical body keeps the floating bar above a tumbling cube.
    public Vector3 HealthBarAnchor
    {
        get
        {
            Bounds bounds = bodyCollider != null && bodyCollider.enabled ? bodyCollider.bounds :
                motor != null ? motor.bounds : new Bounds(transform.position, Vector3.one);
            return new Vector3(bounds.center.x, bounds.max.y, bounds.center.z);
        }
    }

    // Look up the shared arena through this enemy's own horde.
    private ArenaEncounter Encounter => swing != null && swing.Horde != null ? swing.Horde.Encounter : null;
    public LayerMask floor;
    public float chainDamage = 10f, chainThreshold = 4f;
    public int chainLimit = 3;

    // Weak impulses use EnemyStrafe.Push; values above these thresholds temporarily transfer motion to the Rigidbody.
    [Header("Impact Physics")]
    [SerializeField, Min(0f)] private float physicsImpulseThreshold = 3f;
    [SerializeField, Min(0f)] private float angularTumbleThreshold = 1.5f;
    [SerializeField, Min(0f)] private float defaultImpactAngularImpulse = 2f;
    [SerializeField, Min(0f)] private float basicHitUpwardImpulse = 0.25f;
    [SerializeField, Min(0f)] private float basicHitAngularImpulse = 0.5f;
    [SerializeField, Min(0f)] private float blastUpwardImpulse = 1f;
    [SerializeField, Min(0f)] private float blastAngularImpulse = 2f;
    [SerializeField, Min(0f)] private float secondaryCollisionHorizontalMultiplier = 0.7f;
    [SerializeField, Min(0f)] private float secondaryCollisionUpwardImpulse = 2f;
    [SerializeField, Min(0f)] private float secondaryCollisionAngularImpulse = 2f;
    [SerializeField, Min(0f)] private float recoveryExtensionImpulseThreshold = 3f;
    [SerializeField, Min(0f)] private float recoveryExtensionAngularThreshold = 1.5f;

    // Recovery waits for ground contact and settled velocities, then searches for clear floor and NavMesh space.
    [Header("Recovery")]
    [Tooltip("Minimum physics knockdown time before a settled enemy can start getting up.")]
    [SerializeField, Min(0.01f)] private float impactRecoveryDelay = 0.8f;
    [SerializeField, Min(0.1f)] private float maximumImpactDuration = 5f;
    [SerializeField, Min(0f)] private float settledLinearSpeed = 0.2f;
    [SerializeField, Min(0f)] private float settledAngularSpeed = 0.25f;
    [SerializeField, Min(0f)] private float settledDuration = 0.35f;
    [SerializeField, Range(-1f, 1f)] private float uprightDotThreshold = 0.85f;
    [SerializeField, Min(0f)] private float getUpDuration = 0.2f;
    [SerializeField, Min(0.01f)] private float groundProbeRadius = 0.15f;
    [SerializeField, Min(0f)] private float recoverySpaceClearance = 0.05f;
    [SerializeField, Range(1, 32)] private int recoverySearchAttempts = 12;
    [SerializeField, Min(0.1f)] private float navMeshSampleRadius = 0.8f;
    [SerializeField, Min(0.1f)] private float emergencyNavMeshSearchRadius = 4f;
    [SerializeField, Min(1f)] private float emergencyFloorRayDistance = 30f;
    [SerializeField] private int navMeshAgentTypeId;
    [SerializeField] private bool logRecoveryWaitReasons;

    private Rigidbody body;
    private CharacterController motor;
    private Collider bodyCollider;
    private EnemyTestSwing swing;
    private EnemyStrafe strafe;
    private NavMeshPath recoveryPath;
    private NavMeshAgent[] navMeshAgents;
    private bool[] resumeNavMeshAgents;
    private AgentSteering[] steeringAgents;
    private bool[] resumeSteeringAgents;
    private RigidbodyConstraints recoveryConstraints;
    private CollisionDetectionMode normalCollisionMode;
    private RigidbodyInterpolation normalInterpolation;
    private readonly HashSet<EnemyImpact> collisionTargets = new HashSet<EnemyImpact>();

    private float recoverAt;
    private float maximumRecoverAt;
    private float nextEmergencyRecoveryAt;
    private float settledSince = -1f;
    private float getUpStartedAt;
    private float nextRecoveryDebugAt;
    private float debuffUntil;
    private int collisionHopsRemaining;
    private Vector3 lastValidNavMeshPosition;
    private Vector3 impactOriginNavMeshPosition;
    private Vector3 getUpStartPosition;
    private Vector3 getUpTargetPosition;
    private Vector3 getUpTargetNavMeshPoint;
    private Quaternion getUpStartRotation;
    private Quaternion getUpTargetRotation;
    private bool hasLastValidNavMeshPosition;
    private bool hasImpactOriginNavMeshPosition;
    private bool falling;
    private bool grounded;
    private bool gettingUp;
    private bool defeated;
    private bool resumeSwing;
    private bool resumeStrafe;
    private bool resumeMotor;

    // Exposed state lets combat, AI, and horde code distinguish incapacitation from ordinary stun.
    // True during the physical knockdown phase, excluding the controlled get-up interpolation.
    public bool IsFalling => falling && !gettingUp;
    // True while the enemy is moving kinematically toward its validated upright recovery pose.
    public bool IsGettingUp => gettingUp;
    // True while a non-defeated enemy's independent stun deadline is still active.
    public bool IsStunned => !IsDefeated && Time.time < debuffUntil;
    // True after lethal health loss or permanent defeat handling.
    public bool IsDefeated => defeated || health <= 0f;
    // Token eligibility gate used by CombatDirector during attack acquisition.
    public bool CanAcquireAttackToken =>
        isActiveAndEnabled && !IsDefeated && !falling && !gettingUp &&
        !IsStunned && gameObject.activeInHierarchy;

    // Return the active solid body's world bounds center, falling back to the CharacterController bounds.
    public Vector3 BodyCenter
    {
        get
        {
            if (bodyCollider != null && bodyCollider.enabled &&
                bodyCollider.gameObject.activeInHierarchy)
                return bodyCollider.bounds.center;

            return motor != null ? motor.bounds.center : transform.position;
        }
    }

    // Cache required components and movement controllers, validate the solid Rigidbody collider, and establish the
    // normal kinematic upright state used while AI movement owns the enemy.
    private void Awake()
    {
        MaximumHealth = Mathf.Max(1f, health);
        body = GetComponent<Rigidbody>();
        motor = GetComponent<CharacterController>();
        swing = GetComponent<EnemyTestSwing>();
        strafe = GetComponent<EnemyStrafe>();
        recoveryPath = new NavMeshPath();
        navMeshAgents = GetComponentsInChildren<NavMeshAgent>(true);
        resumeNavMeshAgents = new bool[navMeshAgents.Length];
        steeringAgents = GetComponentsInChildren<AgentSteering>(true);
        resumeSteeringAgents = new bool[steeringAgents.Length];

        foreach (Collider candidate in GetComponentsInChildren<Collider>(true))
        {
            if (candidate != motor && candidate.enabled && !candidate.isTrigger)
            {
                bodyCollider = candidate;
                break;
            }
        }

        if (bodyCollider == null || bodyCollider.attachedRigidbody != body)
        {
            Debug.LogError(
                "EnemyImpact requires an enabled, non-trigger body collider attached to its Rigidbody " +
                "(use a child BoxCollider for cube enemies).",
                this
            );
            enabled = false;
            return;
        }

        // Controlled movement owns position normally; the Rigidbody becomes dynamic only during an impact.
        body.isKinematic = true;
        body.useGravity = true;
        body.sleepThreshold = 0f;
        normalCollisionMode = body.collisionDetectionMode;
        normalInterpolation = body.interpolation;
        recoveryConstraints = body.constraints | RigidbodyConstraints.FreezeRotation;
        body.constraints = recoveryConstraints;

        if (floor.value == 0)
            Debug.LogError("EnemyImpact requires the playable floor layer in its Floor mask.", this);

        if (health <= 0f)
            Defeat();
    }

    // Run impact recovery on the physics clock, cache safe NavMesh locations while controlled movement is active, and
    // re-enable a stunned attack script once its stun expires.
    private void FixedUpdate()
    {
        if (defeated)
            return;

        if (health <= 0f)
        {
            Defeat();
            return;
        }

        if (falling)
        {
            if (gettingUp)
                UpdateGetUp();
            else
                UpdateImpactRecovery();
            return;
        }

        CacheLastValidNavMeshPosition();

        if (resumeSwing && Time.time >= debuffUntil && swing != null && !IsDefeated)
        {
            resumeSwing = false;
            swing.enabled = true;
        }
    }

    // Apply damage, then choose a controlled push or dynamic Rigidbody impact from the configured thresholds.
    // Strong later hits can extend knockdown; secondary-collision chains stay within the configured limit.
    // Returns false if this enemy is inactive or defeated.
    public bool ApplyImpact(
        float damage,
        Vector3 impulse,
        float angularImpulse = -1f,
        int secondaryCollisionHops = -1)
    {
        if (!ApplyDamage(damage))
            return false;

        float resolvedAngularImpulse = angularImpulse < 0f
            ? defaultImpactAngularImpulse
            : angularImpulse;
        bool hasLinearImpulse = impulse.sqrMagnitude > 0.0001f;
        bool hasAngularImpulse = resolvedAngularImpulse > 0.0001f;
        bool isSubstantialImpact =
            (hasLinearImpulse &&
             impulse.magnitude >= Mathf.Max(0f, recoveryExtensionImpulseThreshold)) ||
            (hasAngularImpulse &&
             resolvedAngularImpulse >= Mathf.Max(0f, recoveryExtensionAngularThreshold));
        // An existing knockdown remains dynamic; otherwise thresholds keep light combat hits under AI control.
        bool needsPhysics = falling ||
            (hasLinearImpulse && impulse.magnitude >= Mathf.Max(0f, physicsImpulseThreshold)) ||
            (hasAngularImpulse && resolvedAngularImpulse >= Mathf.Max(0f, angularTumbleThreshold)) ||
            strafe == null;

        if (!needsPhysics)
        {
            if (impulse.sqrMagnitude > 0.0001f)
                strafe.Push(impulse / Mathf.Max(0.01f, body.mass));
            return true;
        }

        if (!falling)
            BeginPhysicsImpact(secondaryCollisionHops);
        else if (isSubstantialImpact)
        {
            if (gettingUp)
                CancelGetUpForImpact();

            ExtendRecoveryWindow();
        }

        if (impulse.sqrMagnitude > 0.0001f)
            body.AddForce(impulse, ForceMode.Impulse);

        // Random-axis torque gives the cube a tumble; impact duration is not restarted by minor follow-up contacts.
        if (hasAngularImpulse)
            body.AddTorque(
                Random.onUnitSphere * resolvedAngularImpulse,
                ForceMode.Impulse
            );

        body.WakeUp();
        return true;
    }

    // Compatibility wrapper for callers using the earlier ability-hit name; all work routes through ApplyImpact.
    public void AbilityHit(float damage, Vector3 impulse, float angularImpulse = -1f)
    {
        ApplyImpact(damage, impulse, angularImpulse);
    }

    // Apply a low-damage horizontal suitcase hit with a small upward impulse and limited tumble torque.
    public void LightHit(Vector3 from, float horizontalImpulse)
    {
        Vector3 impulse = Away(from) * Mathf.Max(0f, horizontalImpulse) +
            Vector3.up * basicHitUpwardImpulse;
        ApplyImpact(1f, impulse, basicHitAngularImpulse, 0);
    }

    // Push an enemy away from a source. The optional damage keeps normal staggers harmless by default.
    public void Blast(Vector3 from, float horizontalImpulse, float damage = 0f)
    {
        Vector3 impulse = Away(from) * Mathf.Max(0f, horizontalImpulse) +
            Vector3.up * blastUpwardImpulse;
        ApplyImpact(damage, impulse, blastAngularImpulse, 0);
    }

    // Apply the standard no-damage stagger used when an attack is parried without an elemental response.
    public void ParryStagger(Vector3 from)
    {
        Blast(from, 3f);
    }

    // Apply a timed attack/movement debuff unless the enemy has already been defeated.
    public void Debuff(float seconds)
    {
        if (!IsDefeated)
            ApplyStun(seconds, false);
    }

    // Apply Shock damage and, if the enemy survives, suspend its movement and attack for the stun duration.
    public void ShockHit(float damage, float stunSeconds)
    {
        if (ApplyDamage(damage))
            ApplyStun(stunSeconds, true);
    }

    // Extend the current stun deadline, release attack tokens, and optionally stop EnemyStrafe movement. The attack
    // component remembers whether it should be re-enabled after recovery.
    private void ApplyStun(float seconds, bool stopMovement)
    {
        // Stun has its own deadline; finishing Rigidbody recovery does not erase any remaining Shock duration.
        debuffUntil = Mathf.Max(debuffUntil, Time.time + Mathf.Max(0f, seconds));

        if (swing != null)
        {
            resumeSwing |= swing.enabled;
            swing.SuspendForImpact();
        }

        if (stopMovement && strafe != null)
            strafe.Stun(seconds);
    }

    // Subtract non-negative health once and route lethal or invalid hits through Defeat.
    private bool ApplyDamage(float amount)
    {
        if (!isActiveAndEnabled || defeated || !gameObject.activeInHierarchy)
            return false;

        if (health <= 0f)
        {
            Defeat();
            return false;
        }

        if (amount > 0f)
        {
            float previous = health;
            health = Mathf.Max(0f, health - amount);
            // Only real health loss starts the four-second health bar timer.
            if (health < previous)
                HealthChanged?.Invoke(CurrentHealth, MaximumHealth);
        }

        if (health <= 0f)
        {
            Defeat();
            return false;
        }

        return true;
    }

    // Permanently incapacitate this enemy: release its token and horde membership, stop a dynamic body safely, and
    // deactivate the GameObject so it can never resume movement or attacks.
    private void Defeat()
    {
        if (defeated)
            return;

        defeated = true;
        resumeSwing = false;
        if (swing != null)
        {
            swing.SuspendForImpact();
            if (swing.Horde != null)
                swing.Horde.UnregisterMember(swing);
        }

        if (body != null)
        {
            // Velocity properties may only be cleared while the Rigidbody is dynamic.
            if (!body.isKinematic)
            {
                body.linearVelocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }

            body.constraints = recoveryConstraints;
            body.isKinematic = true;
        }

        falling = false;
        gettingUp = false;
        // The scene keeps HordeSpawner and CombatDirector on a separate parent, so destroying the
        // enemy does not destroy its surviving followers. Retain shared manager objects in older scenes.
        if (GetComponent<HordeSpawner>() != null || GetComponent<CombatDirector>() != null)
        {
            if (strafe != null) strafe.enabled = false;
            foreach (Renderer renderer in GetComponentsInChildren<Renderer>(true))
                if (renderer.GetComponentInParent<EnemyImpact>() == this) renderer.enabled = false;
            foreach (Collider collider in GetComponentsInChildren<Collider>(true))
                if (collider.GetComponentInParent<EnemyImpact>() == this) collider.enabled = false;
            foreach (AgentSteering agent in steeringAgents)
                if (agent != null && agent.GetComponentInParent<EnemyImpact>() == this) agent.enabled = false;
            foreach (NavMeshAgent agent in navMeshAgents)
                if (agent != null && agent.GetComponentInParent<EnemyImpact>() == this) agent.enabled = false;
            enabled = false;
        }
        else
        {
            gameObject.SetActive(false);
            Destroy(gameObject);
        }
    }

    // Return a normalized horizontal direction away from a source, with facing as the zero-distance fallback.
    private Vector3 Away(Vector3 from)
    {
        // Projection removes vertical separation so push direction remains on the arena floor plane.
        Vector3 offset = Vector3.ProjectOnPlane(BodyCenter - from, Vector3.up);
        return offset.sqrMagnitude > 0.0001f
            ? offset.normalized
            : Vector3.ProjectOnPlane(transform.forward, Vector3.up).normalized;
    }

    // Begin a temporary knockdown: suspend all controlled movers, unlock Rigidbody rotation, and establish recovery
    // deadlines and a bounded secondary-collision budget.
    private void BeginPhysicsImpact(int secondaryCollisionHops)
    {
        CacheLastValidNavMeshPosition();
        falling = true;
        // Negative means use the configured default; explicit values are limited to the configured chain cap.
        collisionHopsRemaining = secondaryCollisionHops < 0
            ? Mathf.Max(0, chainLimit)
            : Mathf.Clamp(secondaryCollisionHops, 0, Mathf.Max(0, chainLimit));
        collisionTargets.Clear();
        settledSince = -1f;
        grounded = false;

        impactOriginNavMeshPosition = lastValidNavMeshPosition;
        hasImpactOriginNavMeshPosition = hasLastValidNavMeshPosition;
        recoverAt = Time.time + Mathf.Max(0.01f, impactRecoveryDelay);
        maximumRecoverAt = Time.time + Mathf.Max(0.1f, maximumImpactDuration);
        nextEmergencyRecoveryAt = maximumRecoverAt;

        SuspendControlledMovement();
        // Rotation is unfrozen only while the dynamic body simulates the cube's tumble.
        body.constraints = recoveryConstraints & ~RigidbodyConstraints.FreezeRotation;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        body.isKinematic = false;
        body.WakeUp();
    }

    // Restart the settled timer and extend minimum recovery time without passing the hard maximum deadline.
    private void ExtendRecoveryWindow()
    {
        settledSince = -1f;
        float hardLimit = maximumRecoverAt;
        recoverAt = Mathf.Min(
            hardLimit,
            Mathf.Max(recoverAt, Time.time + Mathf.Max(0.01f, impactRecoveryDelay))
        );
    }

    // Disable attack, strafe, CharacterController, NavMeshAgent, and transform-steering controllers before making the
    // Rigidbody dynamic; parallel movement owners would otherwise fight the physics simulation.
    private void SuspendControlledMovement()
    {
        if (swing != null)
        {
            resumeSwing |= swing.enabled;
            swing.SuspendForImpact();
        }

        if (strafe != null)
        {
            resumeStrafe = strafe.enabled;
            strafe.enabled = false;
        }

        resumeMotor = motor.enabled;
        motor.enabled = false;

        for (int i = 0; i < navMeshAgents.Length; i++)
        {
            NavMeshAgent agent = navMeshAgents[i];
            if (agent == null)
                continue;

            resumeNavMeshAgents[i] = agent.enabled;
            agent.enabled = false;
        }

        // AgentSteering moves transforms directly, so it must not run beside the dynamic body.
        for (int i = 0; i < steeringAgents.Length; i++)
        {
            AgentSteering agent = steeringAgents[i];
            if (agent == null)
                continue;

            resumeSteeringAgents[i] = agent.enabled;
            agent.enabled = false;
        }
    }

    // Wait for minimum knockdown time, valid floor contact, and sustained low linear/angular velocity. If normal
    // recovery cannot find a safe point by the maximum deadline, attempt emergency placement.
    private void UpdateImpactRecovery()
    {
        // If a particularly strong impulse escaped the walls, recover at a clear point inside the room.
        if (Encounter != null && !Encounter.ContainsFloorPoint(body.position, 0f))
        {
            if (Time.time >= nextEmergencyRecoveryAt)
            {
                nextEmergencyRecoveryAt = Time.time + 0.5f;
                TryEmergencyRecovery();
            }
            return;
        }

        grounded = IsGrounded(out Vector3 groundPoint);

        if (Time.time >= maximumRecoverAt)
        {
            if (Time.time >= nextEmergencyRecoveryAt && !TryEmergencyRecovery())
            {
                nextEmergencyRecoveryAt = Time.time + 0.5f;
                LogRecoveryWait("maximum knockdown time reached, but no safe recovery point is available");
            }
            return;
        }

        if (Time.time < recoverAt)
        {
            settledSince = -1f;
            LogRecoveryWait("minimum knockdown duration has not elapsed");
            return;
        }

        if (!grounded)
        {
            settledSince = -1f;
            LogRecoveryWait("enemy is not grounded");
            return;
        }

        // Both translation and rotation must settle; lying still is not enough if the cube is still tilted.
        float linearSpeed = body.linearVelocity.magnitude;
        float angularSpeed = body.angularVelocity.magnitude;
        if (linearSpeed > settledLinearSpeed || angularSpeed > settledAngularSpeed)
        {
            settledSince = -1f;
            LogRecoveryWait("Rigidbody is still moving");
            return;
        }

        if (settledSince < 0f)
            settledSince = Time.time;

        if (Time.time - settledSince < settledDuration)
        {
            LogRecoveryWait("waiting for the settled duration");
            return;
        }

        if (TryFindSafeRecoveryPoint(groundPoint, navMeshSampleRadius, out Vector3 point) &&
            BeginGetUp(point))
            return;

        if (hasLastValidNavMeshPosition &&
            TryFindSafeRecoveryPoint(
                lastValidNavMeshPosition,
                emergencyNavMeshSearchRadius,
                out point) &&
            BeginGetUp(point))
            return;

        LogRecoveryWait("grounded and settled, but no clear connected NavMesh point was found");
    }

    // Probe the body's lower bounds for floor contact and return a slope-validated floor point.
    private bool IsGrounded(out Vector3 groundPoint)
    {
        groundPoint = default;
        if (bodyCollider == null || floor.value == 0)
            return false;

        Bounds bounds = bodyCollider.bounds;
        float probeRadius = Mathf.Max(0.01f, groundProbeRadius);
        Vector3 probeCenter = bounds.center;
        probeCenter.y = bounds.min.y + probeRadius * 0.75f;

        // A floor probe is more reliable than depending on OnCollisionStay ordering.
        if (!Physics.CheckSphere(
                probeCenter,
                probeRadius,
                floor,
                QueryTriggerInteraction.Ignore))
            return false;

        return TryGetFloorPoint(bounds, out groundPoint);
    }

    // Raycast beneath the body bounds and reject steep surfaces that are not safe recovery floors.
    private bool TryGetFloorPoint(Bounds bounds, out Vector3 point)
    {
        Vector3 origin = bounds.center + Vector3.up * (bounds.extents.y + 0.25f);
        float rayDistance = Mathf.Max(
            emergencyFloorRayDistance,
            bounds.size.y + groundProbeRadius + 0.5f
        );

        if (Physics.Raycast(
                origin,
                Vector3.down,
                out RaycastHit hit,
                rayDistance,
                floor,
                QueryTriggerInteraction.Ignore) &&
            hit.normal.y >= 0.55f)
        {
            point = hit.point;
            return true;
        }

        point = default;
        return false;
    }

    // Optionally report the current recovery blocker at most once per second.
    private void LogRecoveryWait(string reason)
    {
        if (!logRecoveryWaitReasons || Time.time < nextRecoveryDebugAt)
            return;

        nextRecoveryDebugAt = Time.time + 1f;
        // Dot is 1 when upright, 0 when sideways, and -1 when upside down.
        float uprightDot = Vector3.Dot(transform.up, Vector3.up);
        Debug.Log(
            $"Enemy recovery waiting: {reason}. Grounded: {grounded}, " +
            $"linear speed: {body.linearVelocity.magnitude:F2}, " +
            $"angular speed: {body.angularVelocity.magnitude:F2}, " +
            $"upright dot: {uprightDot:F2}.",
            this
        );
    }

    // Cache the active controller's latest floor-validated NavMesh point for emergency recovery.
    private void CacheLastValidNavMeshPosition()
    {
        if (motor == null || !motor.enabled || !motor.gameObject.activeInHierarchy)
            return;

        // Keep a floor-validated arena point for a launch that never finds a safe landing.
        // Use the bottom centre, not the lower corner of the capsule's world bounds.
        Vector3 feet = motor.bounds.center;
        feet.y = motor.bounds.min.y;
        NavMeshQueryFilter filter = NavigationFilter();
        if (!NavMesh.SamplePosition(feet, out NavMeshHit hit, navMeshSampleRadius, filter))
            return;

        if ((hit.position - feet).sqrMagnitude > navMeshSampleRadius * navMeshSampleRadius ||
            !HasFloorAt(hit.position) || (Encounter != null && !Encounter.ContainsFloorPoint(hit.position, motor.radius)))
            return;

        lastValidNavMeshPosition = hit.position;
        hasLastValidNavMeshPosition = true;
    }

    // Sample a nearby NavMesh point, confirm the floor beneath it, and require a complete path from impact origin.
    // Returns false rather than moving the enemy to an unreachable or unsupported location.
    private bool TryGetRecoveryPoint(
        Vector3 query, float sampleRadius, out Vector3 recoveryPoint)
    {
        recoveryPoint = default;
        NavMeshQueryFilter filter = NavigationFilter();
        float radius = Mathf.Max(0.1f, sampleRadius);
        if (!NavMesh.SamplePosition(query, out NavMeshHit hit, radius, filter) ||
            (hit.position - query).sqrMagnitude > radius * radius ||
            !HasFloorAt(hit.position) || (Encounter != null && !Encounter.ContainsFloorPoint(hit.position, motor.radius)))
            return false;

        if (hasImpactOriginNavMeshPosition)
        {
            if (!NavMesh.CalculatePath(
                    impactOriginNavMeshPosition,
                    hit.position,
                    filter,
                    recoveryPath) ||
                recoveryPath.status != NavMeshPathStatus.PathComplete)
                return false;
        }

        recoveryPoint = hit.position;
        return true;
    }

    // Verify a sampled NavMesh point has a walkable-enough floor surface beneath it.
    private bool HasFloorAt(Vector3 point)
    {
        float rayLength = Mathf.Max(0.5f, navMeshSampleRadius + 0.5f);
        return Physics.Raycast(
            point + Vector3.up * 0.25f,
            Vector3.down,
            out RaycastHit hit,
            rayLength,
            floor,
            QueryTriggerInteraction.Ignore
        ) && hit.normal.y >= 0.55f;
    }

    // Build a NavMesh query filter using EnemyStrafe's agent type when available.
    private NavMeshQueryFilter NavigationFilter()
    {
        return new NavMeshQueryFilter
        {
            agentTypeID = strafe != null ? strafe.NavMeshAgentTypeId : navMeshAgentTypeId,
            areaMask = NavMesh.AllAreas
        };
    }

    // Apply a bounded secondary impulse when a tumbling enemy hits a living, controlled enemy at sufficient closing
    // speed. Per-impact tracking and hop limits prevent recursive collision loops.
    private void OnCollisionEnter(Collision collision)
    {
        if (!falling || collisionHopsRemaining <= 0)
            return;

        EnemyImpact other = collision.collider.GetComponentInParent<EnemyImpact>();
        if (other == null || other == this || other.falling || other.IsDefeated)
            return;

        Vector3 direction = other.Away(body.position);
        // The dot product keeps only velocity directed toward the other enemy; separating motion does not chain.
        float closingSpeed = Vector3.Dot(body.linearVelocity, direction);
        if (closingSpeed < chainThreshold || collisionTargets.Contains(other))
            return;

        collisionTargets.Add(other);
        int remainingHops = collisionHopsRemaining - 1;
        // Pass the bounded chain forward once; a tumbling enemy cannot repeatedly relaunch neighbors.
        collisionHopsRemaining = 0;

        Vector3 secondaryImpulse =
            direction * (closingSpeed * secondaryCollisionHorizontalMultiplier) +
            Vector3.up * secondaryCollisionUpwardImpulse;
        other.ApplyImpact(
            chainDamage,
            secondaryImpulse,
            secondaryCollisionAngularImpulse,
            remainingHops
        );
    }

    // At the maximum knockdown deadline, try current floor, last safe NavMesh point, then a downward floor ray.
    private bool TryEmergencyRecovery()
    {
        if (IsGrounded(out Vector3 groundPoint) &&
            TryFindSafeRecoveryPoint(
                groundPoint,
                emergencyNavMeshSearchRadius,
                out Vector3 recoveryPoint))
        {
            return BeginGetUp(recoveryPoint);
        }

        if (hasLastValidNavMeshPosition &&
            TryFindSafeRecoveryPoint(
                lastValidNavMeshPosition,
                emergencyNavMeshSearchRadius,
                out recoveryPoint))
        {
            return BeginGetUp(recoveryPoint);
        }

        Vector3 rayOrigin = body.position + Vector3.up * 1.5f;
        if (Physics.Raycast(
                rayOrigin,
                Vector3.down,
                out RaycastHit floorHit,
                emergencyFloorRayDistance,
                floor,
                QueryTriggerInteraction.Ignore) &&
            floorHit.normal.y >= 0.55f &&
            TryFindSafeRecoveryPoint(
                floorHit.point,
                emergencyNavMeshSearchRadius,
                out recoveryPoint))
            return BeginGetUp(recoveryPoint);

        return false;
    }

    // Search first near the requested location, then around it with a bounded golden-angle pattern. Every returned
    // point must be connected, grounded, and clear for the upright CharacterController capsule.
    private bool TryFindSafeRecoveryPoint(
        Vector3 query, float sampleRadius, out Vector3 recoveryPoint)
    {
        if (TryGetRecoveryPoint(query, sampleRadius, out recoveryPoint) &&
            HasSafeRecoverySpace(recoveryPoint, GetUprightRotation()))
            return true;

        float searchRadius = Mathf.Max(0.1f, sampleRadius);
        int attempts = Mathf.Clamp(recoverySearchAttempts, 1, 32);
        for (int i = 0; i < attempts; i++)
        {
            // The golden angle distributes a small fixed number of samples without clustering on radial spokes.
            float angle = i * 2.39996323f;
            // Square-root radial sampling spreads bounded points across the search disk rather than its outer edge.
            float distance = searchRadius *
                Mathf.Sqrt((i + 1f) / attempts);
            Vector3 offset = new Vector3(
                Mathf.Cos(angle) * distance,
                0f,
                Mathf.Sin(angle) * distance
            );

            if (TryGetRecoveryPoint(
                    query + offset,
                    navMeshSampleRadius,
                    out recoveryPoint) &&
                HasSafeRecoverySpace(recoveryPoint, GetUprightRotation()))
                return true;
        }

        recoveryPoint = default;
        return false;
    }

    // Build a world-upright rotation that preserves the enemy's projected horizontal facing direction.
    private Quaternion GetUprightRotation()
    {
        Vector3 forward = Vector3.ProjectOnPlane(body.rotation * Vector3.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.ProjectOnPlane(transform.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.forward;

        // LookRotation uses the horizontal forward vector and world up to remove pitch and roll.
        return Quaternion.LookRotation(forward.normalized, Vector3.up);
    }

    // Compute the root position that places the scaled CharacterController bottom on the NavMesh point.
    private Vector3 RecoveryRootPosition(Vector3 navMeshPoint, Quaternion rotation)
    {
        Vector3 scale = motor.transform.lossyScale;
        float height = motor.height * Mathf.Abs(scale.y);
        Vector3 center = Vector3.Scale(motor.center, scale);
        Vector3 controllerBottomOffset =
            rotation * (center - Vector3.up * (height * 0.5f));

        return navMeshPoint - controllerBottomOffset +
            Vector3.up * recoverySpaceClearance;
    }

    // Test the future upright CharacterController capsule for collisions before restoring controlled movement.
    private bool HasSafeRecoverySpace(Vector3 navMeshPoint, Quaternion rotation)
    {
        Vector3 scale = motor.transform.lossyScale;
        float radius = motor.radius * Mathf.Max(
            Mathf.Abs(scale.x),
            Mathf.Abs(scale.z)
        );
        float height = Mathf.Max(
            motor.height * Mathf.Abs(scale.y),
            radius * 2f
        );
        Vector3 up = rotation * Vector3.up;
        Vector3 center = RecoveryRootPosition(navMeshPoint, rotation) +
            rotation * Vector3.Scale(motor.center, scale);
        float segmentHalfLength = Mathf.Max(0f, height * 0.5f - radius);

        Vector3 bottom = center - up * segmentHalfLength;
        Vector3 top = center + up * segmentHalfLength;
        // Validate the upright controller volume before controlled movement resumes.
        Physics.SyncTransforms();
        Collider[] overlaps = Physics.OverlapCapsule(
            bottom,
            top,
            radius,
            Physics.AllLayers,
            QueryTriggerInteraction.Ignore
        );

        foreach (Collider overlap in overlaps)
        {
            if (overlap == null || overlap == motor || overlap.attachedRigidbody == body)
                continue;

            return false;
        }

        return true;
    }

    // Stop the dynamic body while it is still dynamic, make it kinematic, and prepare a short interpolation to the
    // validated upright pose. Stun duration remains independent and is not reset here.
    private bool BeginGetUp(Vector3 navMeshPoint)
    {
        if (IsDefeated || !falling || gettingUp)
            return false;

        Quaternion targetRotation = GetUprightRotation();
        if (!HasSafeRecoverySpace(navMeshPoint, targetRotation))
            return false;

        if (!body.isKinematic)
        {
            body.linearVelocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
        }

        body.isKinematic = true;
        body.constraints = RigidbodyConstraints.None;
        body.interpolation = RigidbodyInterpolation.Interpolate;

        getUpStartRotation = body.rotation;
        getUpTargetRotation = targetRotation;
        getUpStartPosition = body.position;
        getUpTargetPosition = RecoveryRootPosition(navMeshPoint, targetRotation);
        getUpTargetNavMeshPoint = navMeshPoint;
        getUpStartedAt = Time.time;
        gettingUp = true;
        settledSince = -1f;

        // Already-upright bodies can skip interpolation; tilted cubes use UpdateGetUp.
        float uprightDot = Vector3.Dot(transform.up, Vector3.up);
        if (uprightDot >= uprightDotThreshold || getUpDuration <= 0f)
            CompleteRecovery();

        return true;
    }

    // Interpolate the kinematic Rigidbody toward its safe upright pose, rechecking floor and clearance at the end.
    private void UpdateGetUp()
    {
        float duration = Mathf.Max(0f, getUpDuration);
        float t = duration <= 0f
            ? 1f
            : Mathf.Clamp01((Time.time - getUpStartedAt) / duration);
        // Smooth-step eases position and rotation without changing the configured total get-up duration.
        float eased = t * t * (3f - 2f * t);

        body.MovePosition(Vector3.Lerp(getUpStartPosition, getUpTargetPosition, eased));
        body.MoveRotation(Quaternion.Slerp(getUpStartRotation, getUpTargetRotation, eased));
        if (t < 1f)
            return;

        Physics.SyncTransforms();
        if (!HasFloorAt(getUpTargetNavMeshPoint) ||
            !HasSafeRecoverySpace(getUpTargetNavMeshPoint, getUpTargetRotation))
        {
            CancelGetUpForImpact();
            nextEmergencyRecoveryAt = Time.time + 0.5f;
            LogRecoveryWait("the get-up destination became blocked");
            return;
        }

        CompleteRecovery();
    }

    // Return a get-up interrupted by a substantial new impact to dynamic, rotation-enabled physics.
    private void CancelGetUpForImpact()
    {
        if (!gettingUp)
            return;

        gettingUp = false;
        settledSince = -1f;
        body.constraints = recoveryConstraints & ~RigidbodyConstraints.FreezeRotation;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        body.isKinematic = false;
        body.WakeUp();
    }

    // Finalize one successful recovery, restore normal Rigidbody constraints and saved movement components, then re-
    // enable attacks only if any independent stun has expired.
    private void CompleteRecovery()
    {
        if (IsDefeated || !falling || !gettingUp)
            return;

        body.position = getUpTargetPosition;
        body.rotation = getUpTargetRotation;
        body.constraints = recoveryConstraints;
        body.collisionDetectionMode = normalCollisionMode;
        body.interpolation = normalInterpolation;
        body.isKinematic = true;

        falling = false;
        gettingUp = false;
        grounded = true;
        settledSince = -1f;
        collisionHopsRemaining = 0;
        collisionTargets.Clear();
        lastValidNavMeshPosition = getUpTargetNavMeshPoint;
        hasLastValidNavMeshPosition = true;

        motor.enabled = resumeMotor;
        if (strafe != null)
            strafe.enabled = resumeStrafe;

        RestoreNavMeshAgents(getUpTargetNavMeshPoint);
        for (int i = 0; i < steeringAgents.Length; i++)
        {
            AgentSteering agent = steeringAgents[i];
            if (agent != null)
                agent.enabled = resumeSteeringAgents[i];
        }

        if (resumeSwing && Time.time >= debuffUntil && swing != null && !IsDefeated)
        {
            resumeSwing = false;
            swing.enabled = true;
        }
    }

    // Re-enable only previously active NavMeshAgents and warp any agent that is not on a valid surface.
    private void RestoreNavMeshAgents(Vector3 navMeshPoint)
    {
        for (int i = 0; i < navMeshAgents.Length; i++)
        {
            NavMeshAgent agent = navMeshAgents[i];
            if (agent == null || !resumeNavMeshAgents[i])
                continue;

            agent.enabled = true;
            if (!agent.isOnNavMesh && !agent.Warp(navMeshPoint))
            {
                agent.enabled = false;
                Debug.LogWarning(
                    "A NavMeshAgent could not rejoin the baked arena after impact recovery.",
                    agent
                );
            }
        }
    }
}
