using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

// Owns an enemy's ground movement: token-holder approach, NavMesh pursuit, and waiting-ring circling/separation.
// EnemyTestSwing requests movement states, while EnemyImpact disables this controller during Rigidbody
// knockdown so character movement cannot fight physics.
[RequireComponent(typeof(CharacterController))]
public class EnemyStrafe : MonoBehaviour
{
    // The target is normally assigned by HordeSpawner or EnemyTestSwing.Initialize.
    [Header("Player")]
    [SerializeField] private Transform target;

    // Waiting enemies occupy an outer ring and respect an inner personal-space boundary.
    [Header("Distance From Player")]
    [Tooltip("Waiting enemies approach and circle around this engagement-ring radius.")]
    [SerializeField, Min(0.1f)] private float outerRadius = 4f;
    [Tooltip("Inner boundary of the waiting ring; enemies back away if the player enters it.")]
    [SerializeField, Min(0.1f)] private float innerRadius = 2.5f;
    [SerializeField, Min(0f)] private float exitMargin = 0.4f;

    // Pursuit and orbit speeds are distinct so waiting enemies do not continually push into the player.
    [Header("Movement")]
    [Tooltip("Speed used to reach an available engagement-ring slot.")]
    [SerializeField, Min(0.1f)] private float pursuitSpeed = 5f;
    [Tooltip("Maximum tangential circling speed.")]
    [SerializeField, Min(0.1f)] private float strafeSpeed = 1.8f;
    [SerializeField, Min(0f)] private float backAwaySpeed = 3f;
    [SerializeField, Min(0.01f)] private float slowingDistance = 2f;
    [SerializeField, Min(0.1f)] private float acceleration = 12f;

    // Local separation is applied only while circling; attack movement keeps its intended lunge direction.
    [Header("Flock Separation")]
    [Tooltip("Minimum spacing enforced between enemies that are circling the same player.")]
    [SerializeField, Min(0.01f)] private float separationRadius = 1.2f;
    [Tooltip("Maximum separation contribution while enemies are circling.")]
    [SerializeField, Min(0f)] private float separationSpeed = 1.5f;

    [Header("Navigation")]
    [SerializeField] private int navMeshAgentTypeId = 0;
    [SerializeField, Min(0.01f)] private float navMeshRadius = 0.5f;

    [Header("Combat Ring")]
    [SerializeField, Min(0f)] private float ringRotationSpeed = 15f;
    [SerializeField, Min(0.01f)] private float slotCatchup = 2f;

    private bool hasRingSlot;
    private float ringSlotAngle;
    private readonly List<float> occupiedAngles = new List<float>();

    private NavMeshPath pursuitPath;
    private CharacterController controller;
    private EnemyTestSwing attackSource;
    private Vector3 pendingPushVelocity;

    // Cache the required CharacterController and create a reusable NavMeshPath for pursuit.
    private void Awake()
    {
        controller = GetComponent<CharacterController>();
        attackSource = GetComponent<EnemyTestSwing>();
        pursuitPath = new NavMeshPath();
    }

    // Queue the strongest horizontal combat push for the next movement step.
    public void Push(Vector3 pushVelocity)
    {
    // Keep the strongest horizontal push until the next move.
    pushVelocity.y = 0f;
    if (pushVelocity.sqrMagnitude > pendingPushVelocity.sqrMagnitude)
        pendingPushVelocity = pushVelocity;
    }
    private Vector3[] pursuitCorners = System.Array.Empty<Vector3>();
    private int pursuitCornerIndex;
    private float nextPathRefresh;

    // Create the NavMesh filter used for path sampling and movement validation.
    private NavMeshQueryFilter NavigationFilter => new NavMeshQueryFilter
    {
        agentTypeID = navMeshAgentTypeId,
        areaMask = NavMesh.AllAreas
    };

    private static readonly List<EnemyStrafe> activeEnemies =
        new List<EnemyStrafe>();

    private Transform previousTarget;
    private Vector3 velocity;
    private bool isCircling;
    private float stunnedUntil;

    // Assign the transform around which this enemy approaches and circles.
    public void SetTarget(Transform player)
    {
        target = player;
    }

    // Pause controlled movement for at least the requested duration and clear buffered movement.
    public void Stun(float seconds)
    {
        stunnedUntil = Mathf.Max(stunnedUntil, Time.time + Mathf.Max(0f, seconds));
        velocity = Vector3.zero;
        pendingPushVelocity = Vector3.zero;
        attackMovementLocked = false;
        lungeDistanceRemaining = 0f;
    }

    // Register this active mover and disable AgentSteering if both movement controllers are enabled. A single
    // transform owner prevents two independent movement systems from fighting each frame.
    private void OnEnable()
    {
        AgentSteering competingSteering = GetComponent<AgentSteering>();
        if (competingSteering != null && competingSteering.enabled)
        {
            Debug.LogWarning(
                "AgentSteering was disabled because EnemyStrafe owns movement on this enemy.",
                competingSteering
            );
            competingSteering.enabled = false;
        }

        activeEnemies.Add(this);
    }

    // Remove this mover from the shared ring/separation set and clear transient movement state.
    private void OnDisable()
    {
        activeEnemies.Remove(this);
        previousTarget = null;
        velocity = Vector3.zero;
        isCircling = false;
        pendingPushVelocity = Vector3.zero;
        hasRingSlot = false;
        InReactionZone = false;
        approachingWithToken = false;
    }

    private bool attackMovementLocked;
    private Vector3 lungeDirection;
    private float lungeSpeed;
    private float lungeDistanceRemaining;

    // Lock normal movement during the visible attack warning and clear any pending lunge.
    public void BeginWindup()
    {
        // Stop strafing while the yellow warning is visible.
        attackMovementLocked = true;
        velocity = Vector3.zero;
        lungeDistanceRemaining = 0f;
    }

    // Aim once at the player's current position and convert requested distance/time into a capped lunge speed. The
    // attack coroutine owns the lunge duration; this component applies only the remaining travel distance.
    public void StartLunge(Vector3 playerPosition, float distance, float duration)
    {
        attackMovementLocked = true;

        // Aim once at the player's position when the hitbox turns red.
        Vector3 direction = playerPosition - transform.position;
        direction.y = 0f;

        // Normalize to keep lunge distance independent of how far away the sampled player position is.
        lungeDirection = direction.sqrMagnitude > 0.0001f
            ? direction.normalized
            : Vector3.ProjectOnPlane(transform.forward, Vector3.up).normalized;

        if (lungeDirection.sqrMagnitude > 0.0001f)
            transform.rotation = Quaternion.LookRotation(lungeDirection, Vector3.up);

        lungeDistanceRemaining = Mathf.Max(0f, distance);
        lungeSpeed = lungeDistanceRemaining / Mathf.Max(0.01f, duration);
    }

    // Release attack movement lock and discard unused lunge distance.
    public void StopLunge()
    {
        attackMovementLocked = false;
        lungeDistanceRemaining = 0f;
        velocity = Vector3.zero;
    }
    [Header("Player Reaction Zone")]
    [Tooltip("Distance at which a waiting enemy may request an early attack.")]
    [SerializeField, Min(0.1f)] private float reactionRadius = 2.2f;
    [SerializeField, Min(0f)] private float zoneExitMargin = 0.2f;
    // True while the player is within the current attack-reaction distance.
    public bool InReactionZone { get; private set; }

    [Tooltip("Extra reaction distance while this enemy holds the token and approaches.")]
    [SerializeField, Range(0f, 1.5f)] private float approachZoneBonus = 0.4f;

    [Header("Token Holder Approach")]
    [Tooltip("Maximum speed used to reach the attack distance while holding the token.")]
    [SerializeField, Min(0.1f)] private float attackApproachSpeed = 3f;

    [Header("Gizmos")]
    [SerializeField] private bool showMovementGizmos;

    private bool approachingWithToken;

    // Switch between waiting-ring behavior and approach movement while EnemyTestSwing holds a token.
    public void SetTokenApproach(bool active)
    {
        approachingWithToken = active;
        hasRingSlot = false;
        velocity = Vector3.zero;
        nextPathRefresh = 0f;
    }
    // True when this active mover has a target, is circling, and is not stunned.
    public bool IsStrafing =>
        isActiveAndEnabled && target != null && isCircling && Time.time >= stunnedUntil;
    // Expose the configured agent type so EnemyImpact can validate recovery on the same NavMesh.
    public int NavMeshAgentTypeId => navMeshAgentTypeId;

    // Select movement by priority: stun, token approach, attack lunge, ring circling, or outer-ring pursuit. NavMesh
    // checks constrain movement; separation and suitcase clearance adjust only eligible movement states.
    private void Update()
    {
        // Wait inside the room until the player has entered and the grace period has expired.
        if (attackSource != null && !attackSource.CanEngage)
        {
            hasRingSlot = false;
            InReactionZone = false;
            isCircling = false;
            pendingPushVelocity = Vector3.zero;
            approachingWithToken = false;
            StopLunge();
            nextPathRefresh = 0f;
            return;
        }

        if (target == null)
        {
            hasRingSlot = false;
            InReactionZone = false;
            previousTarget = null;
            velocity = Vector3.zero;
            pendingPushVelocity = Vector3.zero;
            isCircling = false;
            return;
        }

        float deltaTime = Time.deltaTime;
        if (deltaTime <= 0f)
            return;

        if (Time.time < stunnedUntil)
        {
            velocity = Vector3.zero;
            pendingPushVelocity = Vector3.zero;
            return;
        }

        // Refresh the path immediately when we get a new target.
        if (previousTarget != target)
        {
            hasRingSlot = false;
            InReactionZone = false;
            previousTarget = target;
            isCircling = false;
            nextPathRefresh = 0f;
        }

        Vector3 playerPosition = target.position;

        // Use the player's feet for navigation and their position for facing.
        Vector3 playerFeet = playerPosition;
        if (target.TryGetComponent(out CharacterController playerController))
        {
            playerFeet = playerController.bounds.center;
            playerFeet.y = playerController.bounds.min.y;
        }

        Vector3 feet = controller.bounds.center;
        feet.y = controller.bounds.min.y;

        NavMeshQueryFilter filter = NavigationFilter;
        if (!NavMesh.SamplePosition(
            feet, out NavMeshHit start, navMeshRadius, filter))
        {
            hasRingSlot = false;
            isCircling = false;
            InReactionZone = false;
            velocity = Vector3.zero;
            pendingPushVelocity = Vector3.zero;
            nextPathRefresh = 0f;
            return;
        }

        bool foundPlayerPoint = NavMesh.SamplePosition(
            playerFeet, out NavMeshHit playerPoint, navMeshRadius, filter
        );

        // The outward unit vector points from player to enemy; its dot product with travel limits inward motion.
        Vector3 outward = feet - playerFeet;
        outward.y = 0f;
        float distance = outward.magnitude;
        outward = distance > 0.001f ? outward / distance : Vector3.right;

        float outer = outerRadius;
        float inner = Mathf.Min(innerRadius, outer * 0.99f);
        float circleRange = isCircling ? outer + exitMargin : outer;

        // A wall between the enemy and player keeps the enemy in pursuit.
        // A NavMesh ray test prevents ring behavior through walls or across disconnected arena regions.
        bool canCircle = foundPlayerPoint && distance <= circleRange &&
            !NavMesh.Raycast(start.position, playerPoint.position, out _, filter);

        if (!foundPlayerPoint || (isCircling && !canCircle))
            nextPathRefresh = 0f;

        // Token holders receive the configured extra reaction range while approaching attack distance.
        float currentAttackRadius = reactionRadius;
        if (approachingWithToken)
            currentAttackRadius += approachZoneBonus;

        float zoneRange = currentAttackRadius + (InReactionZone ? zoneExitMargin : 0f);
        InReactionZone = canCircle && distance <= zoneRange;
        isCircling = canCircle;

        if (approachingWithToken || attackMovementLocked || !foundPlayerPoint)
            hasRingSlot = false;
        else if (!hasRingSlot)
            ClaimRingSlot(outward);

        Vector3 desiredVelocity = Vector3.zero;

        if (approachingWithToken)
        {
            float stopDistance = Mathf.Max(0.1f, currentAttackRadius - 0.05f);
            if (foundPlayerPoint && distance > stopDistance)
            {
                bool clearPath = !NavMesh.Raycast(
                    start.position, playerPoint.position, out _, filter
                );

                if (clearPath)
                {
                    float remaining = Mathf.Max(0f, distance - stopDistance);
                    float speed = Mathf.Min(attackApproachSpeed, remaining / deltaTime);
                    desiredVelocity = -outward * speed;
                }
                else if (TryGetRingPosition(
                    playerPoint.position,
                    outward,
                    stopDistance,
                    filter,
                    out Vector3 approachPoint))
                {
                    float remaining = Vector3.Distance(start.position, approachPoint);
                    float speed = Mathf.Min(
                        attackApproachSpeed,
                        remaining / deltaTime
                    );
                    desiredVelocity = FollowPursuitPath(
                        start.position, approachPoint, speed, filter
                    );
                }
                else
                {
                    desiredVelocity = FollowPursuitPath(
                        start.position, playerPoint.position, attackApproachSpeed, filter
                    );
                }
            }
        }
        else if (isCircling)
        {
            desiredVelocity = Circle(outward, distance, inner, outer);

            // If one side is blocked, try strafing the other way.
            if (NavMesh.Raycast(
                start.position, start.position + desiredVelocity * 0.25f,
                out _, filter))
            {
                Vector3 tangent = Vector3.Cross(Vector3.up, outward);
                Vector3 sideways = Vector3.Project(desiredVelocity, tangent);
                Vector3 opposite = desiredVelocity - 2f * sideways;

                if (!NavMesh.Raycast(
                    start.position, start.position + opposite * 0.25f,
                    out _, filter))
                {
                    desiredVelocity = opposite;
                }
                else
                {
                    // Keep the spacing adjustment if both sideways directions are blocked.
                    desiredVelocity -= sideways;
                }
            }
        }
        else if (foundPlayerPoint)
        {
            Vector3 slotDirection = RingDirection(ringSlotAngle + RingRotation());
            if (TryGetRingPosition(
                playerPoint.position,
                slotDirection,
                outer,
                filter,
                out Vector3 ringPoint))
            {
                float distanceToRing = Vector3.Distance(start.position, ringPoint);
                float approach = Mathf.Clamp01(distanceToRing / Mathf.Max(0.1f, slowingDistance));
                float speed = Mathf.Min(
                    pursuitSpeed * approach,
                    distanceToRing / deltaTime
                );
                desiredVelocity = FollowPursuitPath(
                    start.position, ringPoint, speed, filter
                );
            }
            else
            {
                desiredVelocity = FollowPursuitPath(
                    start.position, playerPoint.position, pursuitSpeed, filter
                );
            }
        }

        if (IsStrafing && !attackMovementLocked && !approachingWithToken)
            desiredVelocity += Separation();

        if (!attackMovementLocked)
            ApplyGroundedSuitcaseAvoidance(ref desiredVelocity);

        float speedLimit = isCircling
            ? strafeSpeed + Mathf.Max(backAwaySpeed, separationSpeed)
            : pursuitSpeed;

        desiredVelocity = Vector3.ClampMagnitude(desiredVelocity, speedLimit);
        velocity = Vector3.MoveTowards(
            velocity, desiredVelocity, acceleration * deltaTime
        );

        // Check the enemy's movement and the player's push as one step.
        Vector3 step;

        if (attackMovementLocked)
        {
            // Zero travel during yellow. During red, cap travel to the remaining distance.
            float travel = Mathf.Min(lungeSpeed * deltaTime, lungeDistanceRemaining);
            step = lungeDirection * travel;
            lungeDistanceRemaining -= travel;
            velocity = Vector3.zero;
        }
        else
        {
            step = (velocity + pendingPushVelocity) * deltaTime;
            float minimumDistance = approachingWithToken
                ? Mathf.Max(0.1f, currentAttackRadius - 0.05f)
                : isCircling ? inner : outer;
            step = LimitInwardTravel(step, outward, distance, minimumDistance);
        }
        pendingPushVelocity = Vector3.zero;

        if (step.sqrMagnitude > 0.000001f)
        {
            if (NavMesh.Raycast(
                start.position, start.position + step, out NavMeshHit edge, filter))
            {
                Vector3 direction = step.normalized;
                float distanceToEdge = Vector3.Dot(edge.position - start.position, direction);
                float allowedDistance = Mathf.Max(0f, distanceToEdge - 0.02f);
                step = direction * Mathf.Min(step.magnitude, allowedDistance);
            }

            // A final room check covers the edge even if a different navigation surface touches this one.
            ArenaEncounter arena = attackSource != null && attackSource.Horde != null
                ? attackSource.Horde.Encounter : null;
            if (arena == null || arena.ContainsFloorPoint(feet + step, controller.radius))
                controller.Move(step);
        }

        // Keep the front hitbox pointed at the player while strafing.
        Vector3 facing = playerPosition - transform.position;
        facing.y = 0f;
        if (!attackMovementLocked && facing.sqrMagnitude > 0.0001f)
        {
            transform.rotation = Quaternion.LookRotation(facing, Vector3.up);
        }
    }

    // Follow a cached NavMesh path, refreshing it five times per second while the moving player changes position.
    // Returns zero when no usable route or next corner exists.
    private Vector3 FollowPursuitPath(
        Vector3 start, Vector3 goal, float speed, NavMeshQueryFilter filter)
        {
            // Recalculate the route five times per second as the player moves.
            if (Time.time >= nextPathRefresh)
            {
                nextPathRefresh = Time.time + 0.2f;

                bool foundPath = NavMesh.CalculatePath(start, goal, filter, pursuitPath);
                pursuitCorners = foundPath && pursuitPath.status == NavMeshPathStatus.PathComplete
                    ? pursuitPath.corners
                    : System.Array.Empty<Vector3>();

                pursuitCornerIndex = 1; // The first corner is the starting point.
            }

            while (pursuitCornerIndex < pursuitCorners.Length)
            {
                Vector3 corner = pursuitCorners[pursuitCornerIndex];
                Vector3 offset = corner - start;
                offset.y = 0f;

                if (offset.sqrMagnitude > 0.01f)
                    return Seek(corner, speed);

                pursuitCornerIndex++;
            }

            return Vector3.zero;
        }
    // Return a horizontal velocity aimed directly toward a destination at the requested speed.
    private Vector3 Seek(Vector3 destination, float speed)
    {
        Vector3 direction = destination - transform.position;
        direction.y = 0f;
        return direction.normalized * speed;
    }

    // Shorten only the inward component of one movement step when it would cross the minimum player distance. The dot
    // product projects travel onto the outward axis; tangential motion remains unchanged.
    private static Vector3 LimitInwardTravel(
        Vector3 travel, Vector3 outward, float distance, float minimumDistance)
    {
        float inwardTravel = -Vector3.Dot(travel, outward);
        float allowed = Mathf.Max(0f, distance - minimumDistance);
        if (inwardTravel > allowed)
            travel += outward * (inwardTravel - allowed);
        return travel;
    }

    // Project a desired ring point onto the NavMesh and reject samples that collapse inside the ring radius.
    private bool TryGetRingPosition(
        Vector3 center,
        Vector3 direction,
        float radius,
        NavMeshQueryFilter filter,
        out Vector3 ringPosition)
    {
        ringPosition = default;
        direction = Vector3.ProjectOnPlane(direction, Vector3.up);
        if (direction.sqrMagnitude < 0.001f)
            direction = Vector3.right;
        // Normalization ensures the configured ring radius, not vector magnitude, determines distance.
        direction.Normalize();

        Vector3 desiredPosition = center + direction * Mathf.Max(0.1f, radius);
        if (!NavMesh.SamplePosition(
                desiredPosition, out NavMeshHit hit, Mathf.Max(0.1f, navMeshRadius), filter))
            return false;

        Vector3 offset = Vector3.ProjectOnPlane(hit.position - center, Vector3.up);
        if (offset.magnitude < Mathf.Max(0.1f, radius - 0.15f))
            return false;

        ringPosition = hit.position;
        return true;
    }

    // Assign a circling enemy an unoccupied angular slot. Choosing the midpoint of the largest gap spreads waiters
    // around the ring without requiring a central coordinator.
    private void ClaimRingSlot(Vector3 outward)
    {
        occupiedAngles.Clear();

        foreach (EnemyStrafe other in activeEnemies)
        {
            if (other != this && other.target == target && other.hasRingSlot &&
                !other.approachingWithToken && !other.attackMovementLocked)
                occupiedAngles.Add(other.ringSlotAngle);
        }

        if (occupiedAngles.Count == 0)
        {
            // The first enemy starts where it already stands.
            // atan2 converts the current outward direction to a stable angle around the player's vertical axis.
            float currentAngle = Mathf.Atan2(outward.x, outward.z) * Mathf.Rad2Deg;
            ringSlotAngle = Mathf.Repeat(currentAngle - RingRotation(), 360f);
        }
        else
        {
            occupiedAngles.Sort();

            float largestGap = -1f;

            for (int i = 0; i < occupiedAngles.Count; i++)
            {
                float start = occupiedAngles[i];

                // Include the gap that wraps from the last angle back to the first.
                float end = i + 1 < occupiedAngles.Count
                    ? occupiedAngles[i + 1]
                    : occupiedAngles[0] + 360f;

                float gap = end - start;

                if (gap > largestGap)
                {
                    largestGap = gap;
                    ringSlotAngle = Mathf.Repeat(start + gap * 0.5f, 360f);
                }
            }
        }

        hasRingSlot = true;
    }

    // Return the shared time-based angular offset that makes waiting enemies orbit their ring positions.
    private float RingRotation()
    {
        return Mathf.Repeat(Time.time * ringRotationSpeed, 360f);
    }

    // Convert a yaw angle in degrees into a normalized horizontal radial direction.
    private static Vector3 RingDirection(float angle)
    {
        float radians = angle * Mathf.Deg2Rad;
        return new Vector3(Mathf.Sin(radians), 0f, Mathf.Cos(radians));
    }

    // Combine radial correction with tangential motion: back away inside the inner boundary, otherwise move toward the
    // assigned orbit slot while matching the ring's rotation.
    private Vector3 Circle(Vector3 outward, float distance, float inner, float outer)
    {
        if (!hasRingSlot)
            ClaimRingSlot(outward);

        if (distance < inner)
        {
            // The player entered our personal space. Back out before resuming the orbit.
            return outward * backAwaySpeed;
        }

        float currentAngle = Mathf.Atan2(outward.x, outward.z) * Mathf.Rad2Deg;
        float targetAngle = ringSlotAngle + RingRotation();
        // DeltaAngle chooses the shortest signed turn rather than rotating almost a full circle.
        float angleError = Mathf.DeltaAngle(currentAngle, targetAngle);

        // Convert the angular error to distance along the ring.
        float radius = Mathf.Max(distance, 0.1f);
        // Arc length = angle in radians × radius, translating angular slot error into linear catch-up.
        float arcDistance = angleError * Mathf.Deg2Rad * radius;

        // Match the ring's rotation once we're close to the assigned position.
        float orbitSpeed = ringRotationSpeed * Mathf.Deg2Rad * radius;
        float sidewaysSpeed = Mathf.Clamp(
            arcDistance * slotCatchup + orbitSpeed,
            -strafeSpeed,
            strafeSpeed
        );

        Vector3 tangent = Vector3.Cross(Vector3.up, outward);
        Vector3 desiredVelocity = tangent * sidewaysSpeed;

        // Keep waiters at the outer edge; inner remains a hard personal-space boundary.
        float preferredRadius = outer;
        float radialSpeed = Mathf.Clamp(
            (preferredRadius - distance) * slotCatchup,
            -strafeSpeed,
            backAwaySpeed
        );

        return desiredVelocity + outward * radialSpeed;
    }

    // Repel nearby circling peers with a bounded local force; token approaches and lunges are excluded.
    private Vector3 Separation()
    {
        Vector3 push = Vector3.zero;

        foreach (EnemyStrafe other in activeEnemies)
        {
            if (other == this || other.target != target || !other.IsStrafing ||
                other.approachingWithToken || other.attackMovementLocked)
                continue;

            Vector3 away = transform.position - other.transform.position;
            away.y = 0f;
            float distance = away.magnitude;

            // Ignore peers outside the configured local neighborhood.
            if (distance >= separationRadius)
                continue;

            if (distance <= 0.001f)
            {
                // Enemies can arrive from pursuit at the same position.
                // Give the pair opposite sideways directions so they can separate.
                Vector3 outward = transform.position - target.position;
                outward.y = 0f;

                Vector3 sideways = Vector3.Cross(Vector3.up, outward).normalized;
                if (sideways.sqrMagnitude < 0.001f)
                    sideways = Vector3.right;

                push += GetInstanceID() < other.GetInstanceID() ? sideways : -sideways;
            }
            else
            {
                push += (away / distance) * (1f - distance / separationRadius);
            }
        }

        return Vector3.ClampMagnitude(push, 1f) * separationSpeed;
    }

    // Draw optional engagement, reaction, approach, and separation radii for Inspector tuning.
    private void OnDrawGizmosSelected()
    {
        if (!showMovementGizmos)
            return;

        Vector3 center = target != null ? target.position : transform.position;
        center.y = transform.position.y;

        Gizmos.color = new Color(0.2f, 0.8f, 1f, 0.9f);
        Gizmos.DrawWireSphere(center, outerRadius);
        Gizmos.color = new Color(0.2f, 0.8f, 1f, 0.45f);
        Gizmos.DrawWireSphere(center, Mathf.Min(innerRadius, outerRadius));

        Gizmos.color = new Color(1f, 0.8f, 0.2f, 0.9f);
        Gizmos.DrawWireSphere(center, reactionRadius);
        Gizmos.color = new Color(1f, 0.4f, 0.2f, 0.8f);
        Gizmos.DrawWireSphere(center, reactionRadius + approachZoneBonus);

        Gizmos.color = new Color(0.3f, 1f, 0.4f, 0.8f);
        Gizmos.DrawWireSphere(transform.position, separationRadius);
    }

    // Add enough outward velocity to keep enemies outside a grounded suitcase's landing/retrieval clearance radius.
    // The ref parameter adjusts the current movement choice without taking ownership of the suitcase state.
    private void ApplyGroundedSuitcaseAvoidance(ref Vector3 desiredVelocity)
    {
        SuitcaseCombat groundedCase = SuitcaseCombat.GroundCase;
        if (groundedCase == null || !groundedCase.Grounded ||
            groundedCase.transform != target || groundedCase.suitcase == null)
            return;

        // Keep enemies outside the landing blast radius during retrieval.
        float radius = Mathf.Max(0f, groundedCase.clearanceRadius);
        if (radius <= 0f)
            return;

        Vector3 away = Vector3.ProjectOnPlane(
            transform.position - groundedCase.suitcase.position, Vector3.up
        );
        float distance = away.magnitude;
        if (distance >= radius)
            return;

        if (distance < .001f)
            away = Vector3.ProjectOnPlane(transform.position - target.position, Vector3.up);
        if (away.sqrMagnitude < .001f)
            away = Vector3.right;
        away.Normalize();

        float requiredOutwardSpeed = backAwaySpeed * (1f - distance / radius);
        // Dot product measures only the outward part of desired movement; tangential motion does not satisfy clearance.
        float currentOutwardSpeed = Vector3.Dot(desiredVelocity, away);
        if (currentOutwardSpeed < requiredOutwardSpeed)
            desiredVelocity += away * (requiredOutwardSpeed - currentOutwardSpeed);
    }
}