using UnityEngine;
using System.Collections.Generic;

// Optional transform-based steering for pursuit, avoidance, flocking, orbit and ground following.
// SampleScene disables this component while EnemyStrafe is active, so enemies use its ring/pursuit movement.
// No current Assets script calls ConfigureSpawnedFlock.
public class AgentSteering : MonoBehaviour
{
    // Selectable steering algorithm; Flocking combines separation, cohesion, alignment, and orbit.
    public enum SteeringBehavior
    {
        // Move directly toward a position at maximum speed.
        Seek,
        // Predict a moving target's future position, then seek it.
        Pursuit,
        // Reduce speed near a position and stop within a tolerance.
        Arrive,
        // Move directly away from a position.
        Flee,
        // Predict a moving target's future position, then flee it.
        Evade,
        // Choose a point behind a configured obstacle relative to the target.
        Hide,
        // Seek a point on a slowly changing circle ahead of the agent.
        Wander,
        // Steer around the nearest obstacle detected by three forward rays.
        ObstacleAvoidance,
        // Combine neighbor separation, cohesion, alignment, and orbit correction.
        Flocking
    }

    // Detection hysteresis uses an activation radius to start and a larger release radius to avoid rapid toggling.
    [Header("Target Detection")]
    public bool useDetectionRange = false;
    [Min(0f)] public float activationRadius = 8f;
    [Min(0f)] public float releaseRadius = 12f;

    private bool targetDetected;

    [Header("Animation")]
    [Tooltip("Assign the Animator on the animated model child.")]
    public Animator animator;

    [Min(0f)]
    public float animationMovementThreshold = 0.05f;

    private Vector3 previousAnimationPosition;
    private static readonly int isMovingParameter =
        Animator.StringToHash("isMoving");

    // Optional orbital correction adds a stable flocking path around a shared center.
    [Header("Flock Orbit")]
    public Transform orbitCenter;
    [Min(0.1f)] public float orbitRadius = 15f;
    [Min(0f)] public float orbitWeight = 1f;
    [Min(0f)] public float orbitCorrection = 1f;

    // Choose one behavior in the Inspector; target is required only by target-based behaviors.
    [Header("Behavior Selection")]
    public SteeringBehavior behavior = SteeringBehavior.Seek;
    public Transform target;

    // Steering force changes velocity over time; maxSpeed and maxForce bound the result.
    [Header("Movement")]
    public float maxSpeed = 5f;
    public float maxForce = 10f;

    [Header("Arrive")]
    [Min(0.01f)]
    public float slowingRadius = 5f; //when slowing begins for agent
    [Min(0f)]
    public float stoppingDistance = 0.1f; //small tolerance where desired speed becomes zero

    [Header("Wander")]
    public float wanderDistance = 3f;
    public float wanderRadius = 2f;
    public float wanderJitter = 120f;

    private float wanderAngle;

    // Ray origin, width, distance, and weight tune collision avoidance independently of the selected behavior.
    [Header("Obstacle Avoidance")]
    public LayerMask obstacleMask;
    public float detectionDistance = 4f;
    public float agentHalfWidth = 0.6f;
    public float avoidanceWeight = 3f;

    // Enemies always use avoidance. This toggle is optional for flocks.
    public bool combineAvoidance = false;

    [Tooltip("Height of obstacle rays above the agent origin.")]
    [Min(0f)] public float obstacleRayHeight = 0.5f;

    // =====================================================
    // PLAYER CONTACT — TRACK OVERLAPPING PLAYER COLLIDERS
    // Target must reference the player root containing its colliders.
    // Multiple player colliders produce only one message per contact.
    // =====================================================
    private HashSet<Collider> playerContacts = new HashSet<Collider>();

    [Header("Flocking")]
    public float neighborRadius = 6f;
    public float separationRadius = 2f;

    public float separationWeight = 2f;
    public float cohesionWeight = 1f;
    public float alignmentWeight = 1f;

    // Shared scene-local list supports flocking and contact tracking without finding objects every frame.
    // The enemy combat setup normally gives movement ownership to EnemyStrafe when both components are present.
    private static List<AgentSteering> activeAgents =
        new List<AgentSteering>();

    private Vector3 velocity;

    [Header("Pursuit / Evade")]
    [Min(0f)]
    public float maxPredictionTime = 1f;

    [Header("Hide")]
    public Collider[] hidingObstacles;

    [Min(0f)]
    public float hidingClearance = 1f;

    private Vector3 targetVelocity;
    private Vector3 previousTargetPosition;
    private Transform previousTarget;

    // =====================================================
    // GROUND FOLLOWING — SETTINGS
    // Enable for deer; leave disabled for fish or birds.
    // =====================================================
    [Header("Ground Following")]
    public bool followGround = false;
    public LayerMask groundMask;
    public float groundOffset = 0f;
    [Min(0.1f)] public float groundProbeHeight = 5f;
    [Min(0.1f)] public float groundProbeDepth = 50f;
    [Min(0f)] public float descendSpeed = 5f;

    // =====================================================
    // FLOCK FLOATING — SINE WAVE SETTINGS
    // Frequency is cycles per second; amplitude is vertical distance.
    // =====================================================
    [Header("Flock Floating")]
    public bool useSineFloat = false;
    [Min(0f)] public float floatAmplitude = 0.5f;
    [Min(0f)] public float floatFrequency = 0.25f;
    public bool randomizeFloatPhase = true;

    private float floatBaseHeight;
    private float floatPhase;
    private float floatStartTime;

    // Find a child Animator when one was not assigned in the Inspector.
    void Awake()
    {
        // Find the animated child if no Animator was assigned manually.
        if (animator == null)
            animator = GetComponentInChildren<Animator>();
    }

    // Prevent competing movement with EnemyStrafe, register this optional agent, reset its state, and seed flock
    // motion.
    void OnEnable()
    {
        EnemyStrafe combatMovement = GetComponent<EnemyStrafe>();
        if (combatMovement != null && combatMovement.enabled)
        {
            Debug.LogWarning(
                "AgentSteering was disabled because EnemyStrafe owns movement on this enemy.",
                this
            );
            enabled = false;
            return;
        }

        if (!activeAgents.Contains(this))
        {
            activeAgents.Add(this);
        }

        targetDetected = false;
        previousTarget = null;
        targetVelocity = Vector3.zero;
        velocity = Vector3.zero;
        previousAnimationPosition = transform.position;
        InitializeFlockFloating();

        // Give boids initial motion so alignment has
        // a velocity to work with from the beginning.
        if (behavior == SteeringBehavior.Flocking)
        {
            Vector3 forward = transform.forward;
            forward.y = 0f;

            velocity = forward.normalized * maxSpeed;
        }

        SetMovingAnimation(false);
    }

    // Remove this agent from shared collections and clear movement/contact state.
    void OnDisable()
    {
        activeAgents.Remove(this);
        playerContacts.Clear();

        velocity = Vector3.zero;
        targetDetected = false;
        SetMovingAnimation(false);
    }

    // Update the Animator's cached isMoving bool only when a valid controller is assigned.
    void SetMovingAnimation(bool moving)
    {
        if (animator != null &&
            animator.runtimeAnimatorController != null)
        {
            animator.SetBool(isMovingParameter, moving);
        }
    }

    // Apply optional ground/floating height and derive the animation state from actual horizontal displacement.
    void LateUpdate()
    {
        if (useSineFloat && behavior == SteeringBehavior.Flocking)
            UpdateFlockFloating();
        else
            FollowGround();

        // Measure actual horizontal movement, not steering force.
        // An agent can still move when its steering force is zero.
        Vector3 displacement =
            transform.position - previousAnimationPosition;

        displacement.y = 0f;

        float speed = Time.deltaTime > 0f
            ? displacement.magnitude / Time.deltaTime
            : 0f;

        SetMovingAnimation(speed > animationMovementThreshold);

        previousAnimationPosition = transform.position;
    }

    // Estimate horizontal target velocity from successive positions for pursuit and evade prediction.
    void UpdateTargetVelocity()
    {
        if (target == null)
        {
            previousTarget = null;
            targetVelocity = Vector3.zero;
            targetDetected = false;
            return;
        }

        // Record the starting position for a newly assigned target.
        if (target != previousTarget)
        {
            previousTarget = target;
            previousTargetPosition = target.position;
            targetVelocity = Vector3.zero;
            targetDetected = false;
            return;
        }

        if (Time.deltaTime <= 0f)
            return;

        targetVelocity =
            (target.position - previousTargetPosition) / Time.deltaTime;

        targetVelocity.y = 0f;
        previousTargetPosition = target.position;
    }

    // Select the configured steering behavior, combine optional obstacle avoidance, then integrate movement.
    void Update()
    {
        UpdateTargetVelocity();

        // Stand still until the assigned target enters detection range.
        if (!CanSteer())
        {
            velocity = Vector3.zero;
            SetMovingAnimation(false);
            return;
        }

        Vector3 steering;

        // Select which behavior calculates the steering force.
        // CanSteer already checks for a target where one is required.
        switch (behavior)
        {
            case SteeringBehavior.Seek:
                steering = Seek(target.position);
                break;

            case SteeringBehavior.Pursuit:
                steering = Pursuit();
                break;

            case SteeringBehavior.Arrive:
                steering = Arrive(target.position);
                break;

            case SteeringBehavior.Flee:
                steering = Flee(target.position);
                break;

            case SteeringBehavior.Evade:
                steering = Evade();
                break;

            case SteeringBehavior.Hide:
                steering = Hide();
                break;

            case SteeringBehavior.Wander:
                steering = Wander();
                break;

            case SteeringBehavior.ObstacleAvoidance:
                // Provide forward movement for the avoidance test.
                steering = Seek(
                    transform.position + transform.forward * 5f
                );
                break;

            case SteeringBehavior.Flocking:
                steering = Flocking();
                break;

            default:
                velocity = Vector3.zero;
                SetMovingAnimation(false);
                return;
        }

        // Enemies always combine avoidance; flocking combines it only when the Inspector toggle requests it.
        // Slide 44: combine steering forces before applying movement.
        // All non-flocking agents use avoidance for the enemy requirement.
        if (behavior != SteeringBehavior.Flocking || combineAvoidance)
        {
            steering += ObstacleAvoidance() * avoidanceWeight;
        }

        ApplyMovement(steering);
    }

    // =====================================================
    // A. SEEK
    // Steering slides, slide 18.
    // =====================================================
    // Steer toward a target by subtracting current velocity from the desired maximum-speed velocity.
    Vector3 Seek(Vector3 targetPosition)
    {
        Vector3 direction = targetPosition - transform.position;

        // Keep this ground agent moving on the X/Z plane.
        direction.y = 0f;

        Vector3 desiredVelocity = direction.normalized * maxSpeed;

        Vector3 steering = desiredVelocity - velocity;

        return Vector3.ClampMagnitude(steering, maxForce);
    }

    // =====================================================
    // B. PURSUIT
    // =====================================================
    // Predict where a moving target will be, clamp prediction time, then reuse Seek toward that point.
    Vector3 Pursuit()
    {
        // Horizontal distance to the target.
        Vector3 direction = target.position - transform.position;
        direction.y = 0f;

        float distance = direction.magnitude;

        // agent speed + target speed.
        float combinedSpeed =
            velocity.magnitude + targetVelocity.magnitude;

        // Slide 26: distance / combined speed.
        // Avoid division by zero when both are stationary.
        float lookAheadTime = 0f;

        if (combinedSpeed > 0.001f)
        {
            lookAheadTime = distance / combinedSpeed;
        }

        // Additional tuning limit, adjustable in the Inspector.
        lookAheadTime = Mathf.Min(
            lookAheadTime,
            maxPredictionTime
        );

        // Slide 26: position + velocity * look-ahead time.
        Vector3 futurePosition =
            target.position + targetVelocity * lookAheadTime;

        // Pursuit reuses Seek with the predicted position.
        return Seek(futurePosition);
    }

    // =====================================================
    // C. ARRIVE
    // =====================================================
    // Approach a point with speed reduced inside the slowing radius and stop within stoppingDistance.
    Vector3 Arrive(Vector3 targetPosition)
    {
        Vector3 direction = targetPosition - transform.position;
        direction.y = 0f;

        float distance = direction.magnitude;
        float desiredSpeed = 0f;

        if (distance > stoppingDistance)
        {
            // Gradually reduce speed inside the slowing radius.
            float speedScale = Mathf.Clamp01(
                (distance - stoppingDistance) /
                Mathf.Max(0.01f, slowingRadius - stoppingDistance)
            );

            desiredSpeed = maxSpeed * speedScale;
        }

        Vector3 desiredVelocity =
            direction.normalized * desiredSpeed;

        // When desired velocity is zero, this produces braking.
        Vector3 steering = desiredVelocity - velocity;

        return Vector3.ClampMagnitude(steering, maxForce);
    }

    // =====================================================
    // D. FLEE
    // =====================================================
    // Steer away from a target by reversing the horizontal target offset.
    Vector3 Flee(Vector3 targetPosition)
    {
        // Reverse Seek's subtraction to point away from the target.
        Vector3 direction = transform.position - targetPosition;
        direction.y = 0f;

        Vector3 desiredVelocity = direction.normalized * maxSpeed;

        Vector3 steering = desiredVelocity - velocity;

        return Vector3.ClampMagnitude(steering, maxForce);
    }

    // =====================================================
    // E. EVADE
    // =====================================================
    // Predict a moving target's future position and flee from that predicted location.
    Vector3 Evade()
    {
        Vector3 direction = target.position - transform.position;
        direction.y = 0f;

        float distance = direction.magnitude;

        float combinedSpeed =
            velocity.magnitude + targetVelocity.magnitude;

        float lookAheadTime = 0f;

        if (combinedSpeed > 0.001f)
        {
            lookAheadTime = distance / combinedSpeed;
        }

        // Same adjustable prediction limit used by Pursuit.
        lookAheadTime = Mathf.Min(
            lookAheadTime,
            maxPredictionTime
        );

        Vector3 futurePosition =
            target.position + targetVelocity * lookAheadTime;

        // Evade is Flee applied to the predicted position.
        return Flee(futurePosition);
    }

    // =====================================================
    // F. HIDE
    // =====================================================
    // Choose the nearest point behind a configured solid obstacle relative to the target, then arrive there; if none
    // is valid, fall back to Evade.
    Vector3 Hide()
    {
        Vector3 bestHidingPosition = Vector3.zero;
        float closestDistance = Mathf.Infinity;
        bool foundHidingPosition = false;

        if (hidingObstacles != null)
        {
            foreach (Collider obstacle in hidingObstacles)
            {
                if (obstacle == null ||
                    !obstacle.enabled ||
                    !obstacle.gameObject.activeInHierarchy ||
                    obstacle.isTrigger)
                {
                    continue;
                }

                Vector3 obstaclePosition = obstacle.bounds.center;

                // Point from the target through the obstacle.
                Vector3 awayFromTarget =
                    obstaclePosition - target.position;

                awayFromTarget.y = 0f;

                if (awayFromTarget.sqrMagnitude < 0.001f)
                    continue;

                awayFromTarget.Normalize();

                // Approximate the obstacle's horizontal size
                // with a circle enclosing its bounding box.
                Vector3 extents = obstacle.bounds.extents;

                float obstacleRadius = new Vector2(
                    extents.x,
                    extents.z
                ).magnitude;

                // Place the destination beyond the obstacle,
                // on the side opposite the target.
                Vector3 hidingPosition =
                    obstaclePosition +
                    awayFromTarget *
                    (obstacleRadius + hidingClearance);

                hidingPosition.y = transform.position.y;

                float distance = Vector3.Distance(
                    transform.position,
                    hidingPosition
                );

                // Keep the hiding position nearest to this agent.
                if (distance < closestDistance)
                {
                    closestDistance = distance;
                    bestHidingPosition = hidingPosition;
                    foundHidingPosition = true;
                }
            }
        }

        // After checking every obstacle, use the best hiding spot.
        if (foundHidingPosition)
        {
            return Arrive(bestHidingPosition);
        }

        // If no hiding spot was found, flee from the predicted target.
        return Evade();
    }

    // =====================================================
    // G. WANDER
    // =====================================================
    // Move toward a slowly jittering point on a circle placed ahead of the current movement direction.
    Vector3 Wander()
    {
        // Gradually change the point's angle around the circle.
        wanderAngle += Random.Range(-1f, 1f)
            * wanderJitter * Time.deltaTime;

        // Use movement direction, or facing direction when stationary.
        Vector3 forward = velocity.sqrMagnitude > 0.001f
            ? velocity.normalized
            : transform.forward;

        forward.y = 0f;
        forward.Normalize();

        Vector3 right = Vector3.Cross(Vector3.up, forward);

        // Place the circle ahead of the agent.
        Vector3 circleCenter =
            transform.position + forward * wanderDistance;

        float angle = wanderAngle * Mathf.Deg2Rad;

        // Calculate a point on the circle's perimeter.
        Vector3 circleOffset =
            (forward * Mathf.Cos(angle) +
             right * Mathf.Sin(angle)) * wanderRadius;

        Vector3 wanderPosition = circleCenter + circleOffset;

        return Seek(wanderPosition);
    }

    // =====================================================
    // H. OBSTACLE AVOIDANCE
    // =====================================================
    // Cast three forward rays and steer sideways and away from the nearest obstacle hit.
    Vector3 ObstacleAvoidance()
    {
        Vector3 forward = velocity.sqrMagnitude > 0.001f
            ? velocity.normalized
            : transform.forward;

        forward.y = 0f;
        forward.Normalize();

        Vector3 right = Vector3.Cross(Vector3.up, forward);

        // Look farther ahead when moving faster so stopping and turning have more distance.
        float rayLength = detectionDistance
            + velocity.magnitude * 0.5f;

        bool foundObstacle = false;
        RaycastHit closestHit = new RaycastHit();
        float closestDistance = Mathf.Infinity;

        // Cast from the left edge, center, and right edge.
        for (int i = -1; i <= 1; i++)
        {
            Vector3 origin =
                transform.position + Vector3.up * obstacleRayHeight
                + right * agentHalfWidth * i;

            Debug.DrawRay(
                origin,
                forward * rayLength,
                Color.yellow
            );

            if (Physics.Raycast(
                origin,
                forward,
                out RaycastHit hit,
                rayLength,
                obstacleMask,
                QueryTriggerInteraction.Ignore))
            {
                if (hit.distance < closestDistance)
                {
                    closestDistance = hit.distance;
                    closestHit = hit;
                    foundObstacle = true;
                }
            }
        }

        if (!foundObstacle)
            return Vector3.zero;

        // Horizontal surface normal points away from the obstacle.
        Vector3 away = closestHit.normal;
        away.y = 0f;
        away.Normalize();

        // Dot product selects the side with the stronger outward component; head-on contact uses a stable right turn.
        // Choose a sideways direction.
        // For a directly head-on hit, consistently choose right.
        float side = Vector3.Dot(away, right) >= 0f ? 1f : -1f;

        Vector3 avoidanceDirection =
            (right * side + away).normalized;

        // Lower desired speed adds braking while turning away.
        Vector3 desiredVelocity =
            avoidanceDirection * maxSpeed * 0.5f;

        Vector3 steering = desiredVelocity - velocity;

        return Vector3.ClampMagnitude(steering, maxForce);
    }

    // =====================================================
    // FLOCKING — COMBINE THE THREE FORCES
    // Steering PDF, slide 63.
    // =====================================================
    // Blend separation, cohesion, alignment, and optional orbit correction into one steering force.
    Vector3 Flocking()
    {
        Vector3 separation = Separation() * separationWeight;
        Vector3 cohesion = Cohesion() * cohesionWeight;
        Vector3 alignment = Alignment() * alignmentWeight;

        return separation + cohesion + alignment
            + Orbit() * orbitWeight;
    }

    // Combine tangential travel with radial correction to keep the agent near orbitRadius.
    Vector3 Orbit()
    {
        if (orbitCenter == null)
            return Vector3.zero;

        Vector3 outward = transform.position - orbitCenter.position;
        outward.y = 0f;

        float distance = outward.magnitude;

        // Give an agent at the center a usable direction.
        outward = distance > 0.001f
            ? outward / distance
            : Vector3.right;

        // Tangent moves around the center rather than directly toward it.
        Vector3 tangent = Vector3.Cross(Vector3.up, outward);

        // Outside the desired ring: pull inward.
        // Inside the ring: push outward.
        float radiusError = distance - orbitRadius;

        Vector3 desiredVelocity =
            tangent * maxSpeed -
            outward * radiusError * orbitCorrection;

        desiredVelocity = Vector3.ClampMagnitude(
            desiredVelocity, maxSpeed);

        return Vector3.ClampMagnitude(
            desiredVelocity - velocity, maxForce);
    }

    // Return true only for another active-list agent configured for flocking in this same Unity scene.
    bool IsFlockmate(AgentSteering other)
    {
        return other != null &&
            other != this &&
            other.behavior == SteeringBehavior.Flocking &&
            other.gameObject.scene == gameObject.scene;
    }

    // =====================================================
    // FLOCKING A. SEPARATION
    // Steering PDF, slides 58–60.
    // =====================================================
    // Repel nearby flockmates, weighting closer neighbors more strongly to prevent overlap.
    Vector3 Separation()
    {
        Vector3 steering = Vector3.zero;

        foreach (AgentSteering other in activeAgents)
        {
            if (!IsFlockmate(other))
                continue;

            Vector3 away =
                transform.position - other.transform.position;

            away.y = 0f;

            float distance = away.magnitude;

            if (distance > 0.001f && distance < separationRadius)
            {
                // Closer neighbors contribute more strongly.
                // Slide 59 suggests influence = 1 / distance.
                steering += away.normalized / distance;
            }
        }

        return Vector3.ClampMagnitude(steering, maxForce);
    }

    // =====================================================
    // FLOCKING B. COHESION
    // Steering PDF, slide 57.
    // =====================================================
    // Seek the average position of flockmates within neighborRadius.
    Vector3 Cohesion()
    {
        Vector3 positionSum = Vector3.zero;
        int neighborCount = 0;

        foreach (AgentSteering other in activeAgents)
        {
            if (!IsFlockmate(other))
                continue;

            Vector3 offset =
                other.transform.position - transform.position;

            offset.y = 0f;

            if (offset.magnitude < neighborRadius)
            {
                positionSum += other.transform.position;
                neighborCount++;
            }
        }

        if (neighborCount == 0)
            return Vector3.zero;

        Vector3 averagePosition = positionSum / neighborCount;

        // Reuse Seek to move toward the neighbors' center.
        return Seek(averagePosition);
    }

    // =====================================================
    // FLOCKING C. ALIGNMENT
    // Steering PDF, slides 61–62.
    // =====================================================
    // Steer toward the average velocity of nearby flockmates.
    Vector3 Alignment()
    {
        Vector3 velocitySum = Vector3.zero;
        int neighborCount = 0;

        foreach (AgentSteering other in activeAgents)
        {
            if (!IsFlockmate(other))
                continue;

            Vector3 offset =
                other.transform.position - transform.position;

            offset.y = 0f;

            if (offset.magnitude < neighborRadius)
            {
                velocitySum += other.velocity;
                neighborCount++;
            }
        }

        if (neighborCount == 0)
            return Vector3.zero;

        Vector3 averageVelocity = velocitySum / neighborCount;

        Vector3 steering = averageVelocity - velocity;

        return Vector3.ClampMagnitude(steering, maxForce);
    }

    // =====================================================
    // SHARED MOVEMENT
    // Steering slides, slide 13.
    // =====================================================
    // Integrate steering into bounded velocity and position, then orient the agent along its movement.
    void ApplyMovement(Vector3 steering)
    {
        // Treat mass as 1: steering force becomes acceleration.
        steering = Vector3.ClampMagnitude(steering, maxForce);

        // Velocity = velocity + acceleration * timestep.
        velocity += steering * Time.deltaTime;
        velocity = Vector3.ClampMagnitude(velocity, maxSpeed);

        // Position = position + velocity * timestep.
        transform.position += velocity * Time.deltaTime;

        // Face the direction of movement.
        if (velocity.sqrMagnitude > 0.001f)
        {
            transform.rotation =
                Quaternion.LookRotation(velocity, Vector3.up);
        }
    }

    // Apply flock settings after Instantiate has already called OnEnable, so the new values initialize correctly.
    // This helper is available but has no current caller in the Assets scripts.
    public void ConfigureSpawnedFlock(
        Transform sharedCenter, bool floating, float amplitude,
        float frequency, bool randomPhase)
    {
        behavior = SteeringBehavior.Flocking;
        target = null;
        orbitCenter = sharedCenter;
        followGround = false;
        useSineFloat = floating;
        floatAmplitude = Mathf.Max(0f, amplitude);
        floatFrequency = Mathf.Max(0f, frequency);
        randomizeFloatPhase = randomPhase;

        Vector3 forward = transform.forward;
        forward.y = 0f;
        velocity = forward.normalized * maxSpeed;

        InitializeFlockFloating();
        UpdateFlockFloating();
        previousAnimationPosition = transform.position;
    }

    // =====================================================
    // FLOCK FLOATING — FIXED BASE HEIGHT
    // Never add the sine offset to the previous frame's height.
    // =====================================================
    // Cache a stable base height, start time, and optional random phase for vertical flock animation.
    void InitializeFlockFloating()
    {
        floatBaseHeight = transform.position.y;
        floatStartTime = Time.time;
        floatPhase = randomizeFloatPhase
            ? Random.Range(0f, Mathf.PI * 2f)
            : 0f;
    }

    // Set world height to a sine wave around the cached base, avoiding cumulative frame-to-frame drift.
    void UpdateFlockFloating()
    {
        if (!useSineFloat || behavior != SteeringBehavior.Flocking)
            return;

        float elapsed = Time.time - floatStartTime;
        float wave = Mathf.Sin(
            elapsed * floatFrequency * Mathf.PI * 2f + floatPhase);

        Vector3 position = transform.position;
        position.y = floatBaseHeight + wave * floatAmplitude;
        transform.position = position;
    }

    // =====================================================
    // GROUND FOLLOWING — DOWNWARD RAYCAST
    // Follow terrain height without changing horizontal steering.
    // =====================================================
    // Probe beneath the agent and adjust height to terrain without changing horizontal movement.
    void FollowGround()
    {
        if (!followGround)
            return;

        Vector3 position = transform.position;
        // Start above the agent so rising terrain can be detected.
        Vector3 origin = position + Vector3.up * groundProbeHeight;
        float rayLength = groundProbeHeight + groundProbeDepth;
        Debug.DrawRay(origin, Vector3.down * rayLength, Color.green);

        if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit,
            rayLength, groundMask, QueryTriggerInteraction.Ignore))
        {
            float groundY = hit.point.y + groundOffset;
            // Rise immediately to avoid sinking into uphill terrain.
            if (position.y < groundY)
                position.y = groundY;
            else
            {
                // Descend smoothly and stop at the ground.
                position.y = Mathf.MoveTowards(
                    position.y, groundY, descendSpeed * Time.deltaTime);
            }
            transform.position = position;
        }
        // No ground detected within reach: keep the current height.
    }

    // Check target requirements and optional activation/release radii before the selected behavior runs.
    bool CanSteer()
    {
        bool needsTarget =
            behavior == SteeringBehavior.Seek ||
            behavior == SteeringBehavior.Pursuit ||
            behavior == SteeringBehavior.Arrive ||
            behavior == SteeringBehavior.Flee ||
            behavior == SteeringBehavior.Evade ||
            behavior == SteeringBehavior.Hide;

        // Flocking, wandering and avoidance remain independent.
        if (!needsTarget)
            return true;

        if (target == null)
        {
            targetDetected = false;
            return false;
        }

        if (!useDetectionRange)
            return true;

        // Keep reacting until the target leaves the larger radius.
        float radius = targetDetected
            ? Mathf.Max(activationRadius, releaseRadius)
            : activationRadius;

        targetDetected =
            (target.position - transform.position).sqrMagnitude
            <= radius * radius;

        return targetDetected;
    }

    // =====================================================
    // PLAYER CONTACT — HIT / WIN MESSAGES
    // Use a body-sized trigger and kinematic Rigidbody on this agent.
    // Detection range controls steering; touching is a separate event.
    // =====================================================
    // Identify colliders belonging to the configured target hierarchy.
    bool IsPlayerCollider(Collider other)
    {
        return target != null &&
            (other.transform == target || other.transform.IsChildOf(target));
    }

    // Log the first target contact for the current overlap, according to this agent's selected behavior.
    void OnTriggerEnter(Collider other)
    {
        if (!isActiveAndEnabled || !IsPlayerCollider(other))
            return;

        // Remove stale references before checking for a new contact.
        playerContacts.RemoveWhere(collider =>
            collider == null || !collider.enabled ||
            !collider.gameObject.activeInHierarchy);

        bool firstContact = playerContacts.Count == 0;
        if (!playerContacts.Add(other) || !firstContact)
            return;

        if (behavior == SteeringBehavior.Seek ||
            behavior == SteeringBehavior.Pursuit)
        {
            Debug.Log("Player hit by " + name + "!", this);
        }
        else if (behavior == SteeringBehavior.Evade ||
                 behavior == SteeringBehavior.Hide)
        {
            Debug.Log("You win! You caught " + name + "!", this);
        }
    }

    // Remove an exiting target collider so a later distinct contact can be reported.
    void OnTriggerExit(Collider other)
    {
        playerContacts.Remove(other);
    }
}
