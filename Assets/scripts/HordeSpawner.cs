using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

// Initializes one leader-based mini-horde and places followers around that leader. It validates each candidate
// against the NavMesh, spacing, player, obstacles, and bounded search settings, then assigns every accepted
// enemy to the same player, CombatDirector, and horde membership list.
[RequireComponent(typeof(CombatDirector))]
public class HordeSpawner : MonoBehaviour
{
    // Nested follower instantiation is guarded because Awake runs synchronously during Instantiate.
    private static int followerInstantiationDepth;

    // totalEnemies includes the starting leader; each remaining enemy is cloned from enemyPrefab.
    [Header("Horde")]
    [Tooltip("Total horde size including the leader; followers spawned = this value minus one.")]
    [SerializeField] private EnemyTestSwing startingEnemy;
    [SerializeField] private EnemyTestSwing enemyPrefab;
    [SerializeField, Min(1)] private int totalEnemies = 3;

    [Header("Arena")]
    // Optional encounter shared by both hordes; older test scenes can leave it empty.
    [SerializeField] private ArenaEncounter encounter;
    public ArenaEncounter Encounter => encounter;

    [Header("Player")]
    [SerializeField] private PlayerMovement player;
    [SerializeField] private Collider suitcaseCollider;

    // Search begins compactly and expands only after enough rejected candidates, up to a hard maximum radius.
    [Header("Spawn Area Around Leader")]
    [SerializeField, Min(0f)] private float minSpawnRadius = 2f;
    [SerializeField, Min(0.1f)] private float maxSpawnRadius = 3f;
    [Tooltip("Outer search limit after rejected placements trigger progressive expansion.")]
    [SerializeField, Min(0.1f)] private float maximumExpandedSpawnRadius = 5f;
    [Tooltip("How far the outer search radius grows after repeated rejected candidates.")]
    [SerializeField, Min(0.1f)] private float spawnRadiusExpansionStep = 1f;
    [SerializeField, Min(0.1f)] private float minSpawnSpacing = 1.2f;
    [SerializeField, Min(0f)] private float spawnClearance = 0.1f;
    [Tooltip("Include walls, the player, and enemy layers; exclude only irrelevant colliders.")]
    [SerializeField] private LayerMask spawnBlockingLayers = ~0;

    // Per-follower and global limits keep startup work bounded even when the arena has little valid floor.
    [Header("Navigation")]
    [SerializeField] private int navMeshAgentTypeId = 0;
    [SerializeField, Min(0.1f)] private float navMeshSearchDistance = 0.8f;
    [SerializeField, Range(1, 100)] private int spawnAttemptsPerFollower = 30;
    [Tooltip("Hard cap on candidate checks for this startup spawn operation.")]
    [SerializeField, Min(1)] private int maximumSpawnAttempts = 3000;

    [Header("Diagnostics")]
    [SerializeField] private bool logSpawnDiagnostics;

    private readonly Collider[] spawnOverlapBuffer = new Collider[64];

    // Validate the leader and prefab, initialize horde membership, then attempt bounded NavMesh-valid follower
    // placement. Rejections never force an enemy into an overlap; optional diagnostics report which checks
    // prevented placement.
    private void Awake()
    {
        // A cloned prefab may contain its own spawner; nested Awake calls must not recursively create hordes.
        if (followerInstantiationDepth > 0)
        {
            enabled = false;
            return;
        }

        if (IsAssignedFollowerPrefab())
        {
            enabled = false;
            return;
        }

        if (startingEnemy == null || player == null || suitcaseCollider == null ||
            (totalEnemies > 1 && enemyPrefab == null))
        {
            Debug.LogError(
                "Assign the leader, player, suitcase collider, and follower prefab.",
                this
            );
            return;
        }

        CharacterController leaderController =
            startingEnemy.GetComponent<CharacterController>();
        EnemyImpact leaderImpact = startingEnemy.GetComponent<EnemyImpact>();
        EnemyStrafe leaderStrafe = startingEnemy.GetComponent<EnemyStrafe>();
        CharacterController followerController = totalEnemies > 1
            ? enemyPrefab.GetComponent<CharacterController>()
            : null;
        EnemyImpact followerImpact = totalEnemies > 1
            ? enemyPrefab.GetComponent<EnemyImpact>()
            : null;
        EnemyStrafe followerStrafe = totalEnemies > 1
            ? enemyPrefab.GetComponent<EnemyStrafe>()
            : null;

        if (!startingEnemy.gameObject.activeInHierarchy ||
            leaderImpact == null || !leaderImpact.enabled || leaderImpact.IsDefeated ||
            !startingEnemy.enabled || leaderController == null ||
            !leaderController.enabled || leaderStrafe == null || !leaderStrafe.enabled)
        {
            Debug.LogError(
                "The leader must be active and have EnemyImpact, EnemyStrafe, and a CharacterController.",
                this
            );
            return;
        }

        if (startingEnemy.Horde != null && startingEnemy.Horde != this)
        {
            Debug.LogError("The leader is already registered to another horde.", this);
            return;
        }

        if (totalEnemies > 1 &&
            (!enemyPrefab.gameObject.activeSelf || !enemyPrefab.enabled ||
             followerController == null || !followerController.enabled ||
             followerImpact == null || !followerImpact.enabled || followerImpact.IsDefeated ||
             followerStrafe == null || !followerStrafe.enabled))
        {
            Debug.LogError(
                "The follower prefab must have EnemyImpact, EnemyStrafe, and a CharacterController.",
                enemyPrefab
            );
            return;
        }

        CombatDirector director = null;
        foreach (CombatDirector candidateDirector in GetComponents<CombatDirector>())
        {
            if (candidateDirector != null && candidateDirector.isActiveAndEnabled)
            {
                director = candidateDirector;
                break;
            }
        }

        if (director == null)
        {
            Debug.LogError("Each horde requires an enabled local CombatDirector.", this);
            return;
        }

        if (encounter != null)
            encounter.RegisterHorde(this);

        // The leader is the first member and receives the same references as every follower.
        startingEnemy.Initialize(player, suitcaseCollider, director, this);

        if (totalEnemies <= 1)
            return;

        if (maxSpawnRadius <= minSpawnRadius)
        {
            Debug.LogError("Max Spawn Radius must exceed Min Spawn Radius.", this);
            return;
        }

        bool followerHasSpawner =
            enemyPrefab.GetComponentInChildren<HordeSpawner>(true) != null;
        if (followerHasSpawner)
        {
            Debug.LogWarning(
                "The follower prefab contains HordeSpawner components; they will be disabled on clones.",
                this
            );
        }

        // All placement measurements use controller feet because EnemyStrafe navigates from there.
        Vector3 leaderFeet = ControllerFeet(leaderController);
        Vector3 followerRootOffset =
            enemyPrefab.transform.position - ControllerFeet(followerController);

        NavMeshQueryFilter filter = new NavMeshQueryFilter
        {
            agentTypeID = navMeshAgentTypeId,
            areaMask = NavMesh.AllAreas
        };

        if (!NavMesh.SamplePosition(
            leaderFeet, out NavMeshHit center, navMeshSearchDistance, filter))
        {
            Debug.LogWarning("The leader's feet are outside the baked NavMesh.", this);
            return;
        }

        var occupied = new List<Vector3> { leaderFeet };
        var path = new NavMeshPath();
        Physics.SyncTransforms();

        // Require both the user's spacing and enough room for the two scaled CharacterControllers plus clearance.
        float physicalSpacing = WorldControllerRadius(leaderController) +
            WorldControllerRadius(followerController) + 2f * Mathf.Max(0f, spawnClearance);
        float requiredSpacing = Mathf.Max(minSpawnSpacing, physicalSpacing);
        long requestedAttempts = (long)(totalEnemies - 1) *
            Mathf.Clamp(spawnAttemptsPerFollower, 1, 100);
        int configuredAttemptLimit = Mathf.Max(1, maximumSpawnAttempts);
        // One shared cap bounds the complete spawn operation, not just an individual follower loop.
        int attemptBudget = requestedAttempts < configuredAttemptLimit
            ? (int)requestedAttempts
            : configuredAttemptLimit;
        int attemptsUsed = 0;
        int navMeshRejections = 0;
        int radiusRejections = 0;
        int spacingRejections = 0;
        int pathRejections = 0;
        int otherRejections = 0;
        int obstacleOverlapRejections = 0;
        int playerOverlapRejections = 0;
        int rejectedSinceExpansion = 0;
        Collider firstObstacleBlocker = null;
        Collider firstPlayerBlocker = null;
        int rejectionsBeforeExpansion = Mathf.Max(
            1,
            Mathf.CeilToInt(Mathf.Clamp(spawnAttemptsPerFollower, 1, 100) * 0.25f)
        );
        float activeSearchRadius = maxSpawnRadius;
        float maximumSearchRadius = Mathf.Max(
            maxSpawnRadius,
            maximumExpandedSpawnRadius
        );
        float expansionStep = Mathf.Max(0.1f, spawnRadiusExpansionStep);

        // Each candidate is independently tested; failed placement only consumes budget and may trigger radius growth.
        while (occupied.Count < totalEnemies && attemptsUsed < attemptBudget)
        {
            attemptsUsed++;
            float angle = Random.Range(0f, Mathf.PI * 2f);
            // Sampling uniformly between squared radii avoids clustering candidates near the center of the annulus.
            float radius = Mathf.Sqrt(Random.Range(
                minSpawnRadius * minSpawnRadius,
                activeSearchRadius * activeSearchRadius
            ));

            Vector3 offset = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
            Vector3 candidate = leaderFeet + offset * radius;
            bool placedFollower = false;

            if (!NavMesh.SamplePosition(
                candidate, out NavMeshHit hit, navMeshSearchDistance, filter))
            {
                navMeshRejections++;
            }
            else
            {
                // Sampling can shift a point near a wall. Check its final position.
                Vector3 fromLeader = hit.position - leaderFeet;
                fromLeader.y = 0f;
                float distance = fromLeader.magnitude;

                if ((encounter != null && !encounter.ContainsFloorPoint(hit.position, WorldControllerRadius(followerController))) ||
                    distance < minSpawnRadius || distance > activeSearchRadius)
                {
                    radiusRejections++;
                    otherRejections++;
                }
                else if (!HasSpacing(hit.position, occupied, requiredSpacing))
                {
                    spacingRejections++;
                }
                else if (!NavMesh.CalculatePath(
                             center.position, hit.position, filter, path) ||
                         path.status != NavMeshPathStatus.PathComplete)
                {
                    pathRejections++;
                    otherRejections++;
                }
                else
                {
                    Vector3 clonePosition = hit.position + followerRootOffset;
                    if (!SpawnSpaceIsClear(
                            clonePosition,
                            followerController,
                            startingEnemy.transform.rotation,
                            out bool overlapsPlayer,
                            out Collider playerBlockingCollider,
                            out Collider blockingCollider))
                    {
                        if (overlapsPlayer)
                        {
                            playerOverlapRejections++;
                            if (firstPlayerBlocker == null)
                                firstPlayerBlocker = playerBlockingCollider;
                        }

                        if (blockingCollider != null)
                        {
                            obstacleOverlapRejections++;
                            if (firstObstacleBlocker == null)
                                firstObstacleBlocker = blockingCollider;
                        }
                    }
                    else
                    {
                        EnemyTestSwing clone;
                        // Instantiate calls Awake synchronously; nested prefab spawners see this guard.
                        followerInstantiationDepth++;
                        try
                        {
                            clone = Instantiate(
                                enemyPrefab,
                                clonePosition,
                                startingEnemy.transform.rotation,
                                transform
                            );
                        }
                        finally
                        {
                            followerInstantiationDepth--;
                        }

                        DisableFollowerSpawners(clone);
                        occupied.Add(hit.position);
                        clone.name = $"Enemy {occupied.Count}";
                        clone.Initialize(player, suitcaseCollider, director, this);
                        Physics.SyncTransforms();
                        placedFollower = true;
                    }
                }
            }

            if (placedFollower)
            {
                rejectedSinceExpansion = 0;
                continue;
            }

            rejectedSinceExpansion++;
            // Expand gradually after a batch of failures; successful placements restart this rejection count.
            if (activeSearchRadius < maximumSearchRadius &&
                rejectedSinceExpansion >= rejectionsBeforeExpansion)
            {
                activeSearchRadius = Mathf.Min(
                    maximumSearchRadius,
                    activeSearchRadius + expansionStep
                );
                rejectedSinceExpansion = 0;
            }
        }

        if (logSpawnDiagnostics)
        {
            Debug.Log(
                $"Horde placement requested {totalEnemies} total enemies; " +
                $"placed {occupied.Count} total ({occupied.Count - 1} followers) " +
                $"after {attemptsUsed} candidate attempts " +
                $"(requested budget {requestedAttempts}, effective cap {attemptBudget}). " +
                $"Search radius reached {activeSearchRadius:F1}/{maximumSearchRadius:F1} m. " +
                $"Rejections: NavMesh={navMeshRejections}, " +
                $"obstacle overlap={obstacleOverlapRejections}, " +
                $"player overlap={playerOverlapRejections}, " +
                $"enemy spacing={spacingRejections}, other={otherRejections} " +
                $"(radius={radiusRejections}, path={pathRejections}); " +
                $"first obstacle={DescribeCollider(firstObstacleBlocker)}, " +
                $"first player blocker={DescribeCollider(firstPlayerBlocker)}.",
                this
            );
        }

        if (occupied.Count < totalEnemies)
        {
            Debug.LogWarning(
                $"Placed {occupied.Count} of {totalEnemies} enemies " +
                $"({occupied.Count - 1} of {totalEnemies - 1} followers). " +
                $"Expanded spawn radius to {activeSearchRadius:F1} m " +
                $"(maximum {maximumSearchRadius:F1} m); increase the maximum radius, " +
                "attempt budget, or available navigable space.",
                this
            );
        }
    }

    private readonly List<EnemyTestSwing> members = new List<EnemyTestSwing>();

    // Add a live, non-defeated member once so horde abilities can query the group.
    public void RegisterMember(EnemyTestSwing member)
    {
        if (member == null || !member.gameObject.activeInHierarchy)
            return;

        EnemyImpact impact = member.GetComponent<EnemyImpact>();
        if (impact != null && impact.isActiveAndEnabled &&
            !impact.IsDefeated && !members.Contains(member))
        {
            members.Add(member);
            // Runtime bars use the enemy's health, including for dynamically spawned followers.
            if (encounter != null && member.GetComponent<CombatHealthBar>() == null)
                member.gameObject.AddComponent<CombatHealthBar>();
        }
    }

    // Remove a member during defeat, disable, reassignment, or destruction.
    public void UnregisterMember(EnemyTestSwing member)
    {
        if (!ReferenceEquals(member, null))
            members.Remove(member);
    }

    // Clear and refill a caller-provided list with living active enemy impacts, pruning stale membership as it goes.
    // Shock uses this list to choose targets from the attacker's actual horde.
    public void GetLivingMembers(List<EnemyImpact> results)
    {
        results.Clear();
        for (int i = members.Count - 1; i >= 0; i--)
        {
            EnemyTestSwing member = members[i];
            if (member == null)
            {
                members.RemoveAt(i);
                continue;
            }

            if (!member.gameObject.activeInHierarchy)
            {
                members.RemoveAt(i);
                continue;
            }

            EnemyImpact impact = member.GetComponent<EnemyImpact>();
            if (impact == null || !impact.isActiveAndEnabled || impact.IsDefeated)
            {
                members.RemoveAt(i);
                continue;
            }

            results.Add(impact);
        }
    }

    // Reject a candidate whose horizontal distance from any already-occupied spawn is too small.
    private bool HasSpacing(Vector3 point, List<Vector3> occupied, float requiredSpacing)
    {
        foreach (Vector3 other in occupied)
        {
            Vector3 offset = point - other;
            offset.y = 0f;

            // Compare squared distance with squared spacing to avoid a square root for each occupied point.
            if (offset.sqrMagnitude < requiredSpacing * requiredSpacing)
                return false;
        }

        return true;
    }

    // Test the candidate CharacterController capsule against blocking layers, separately identifying player overlaps.
    // A full non-alloc buffer is treated as blocked because additional colliders may have been omitted.
    private bool SpawnSpaceIsClear(
        Vector3 rootPosition,
        CharacterController controller,
        Quaternion rotation,
        out bool overlapsPlayer,
        out Collider playerBlockingCollider,
        out Collider blockingCollider)
    {
        float scaleX = Mathf.Abs(controller.transform.lossyScale.x);
        float scaleY = Mathf.Abs(controller.transform.lossyScale.y);
        float scaleZ = Mathf.Abs(controller.transform.lossyScale.z);
        float baseRadius = controller.radius * Mathf.Max(scaleX, scaleZ);
        float height = Mathf.Max(controller.height * scaleY, baseRadius * 2f);
        float clearance = Mathf.Max(0f, spawnClearance);
        float segmentHalfLength = Mathf.Max(0f, height * 0.5f - baseRadius);

        // The controller sits on the spawned enemy root; Transform.root may be a scene parent.
        Quaternion rotationDelta = rotation * Quaternion.Inverse(controller.transform.rotation);
        Vector3 centerOffset = rotationDelta *
            (controller.transform.TransformPoint(controller.center) - controller.transform.position);
        Vector3 center = rootPosition + centerOffset;
        Vector3 bottom = center - Vector3.up * segmentHalfLength +
            Vector3.up * (clearance + 0.02f);
        Vector3 top = center + Vector3.up * segmentHalfLength +
            Vector3.up * clearance;

        overlapsPlayer = false;
        playerBlockingCollider = null;
        blockingCollider = null;
        // The capsule query ignores trigger-only attack hitboxes and never treats floor contact as an obstacle layer
        // unless the configured blocking mask explicitly includes that floor layer.
        int overlapCount = Physics.OverlapCapsuleNonAlloc(
            bottom,
            top,
            baseRadius + clearance,
            spawnOverlapBuffer,
            spawnBlockingLayers,
            QueryTriggerInteraction.Ignore
        );

        if (overlapCount == spawnOverlapBuffer.Length)
        {
            blockingCollider = spawnOverlapBuffer[0];
            return false;
        }

        for (int i = 0; i < overlapCount; i++)
        {
            Collider overlap = spawnOverlapBuffer[i];
            if (overlap != null && overlap.enabled && overlap.gameObject.activeInHierarchy)
            {
                if (IsPlayerOverlap(overlap))
                {
                    overlapsPlayer = true;
                    if (playerBlockingCollider == null)
                        playerBlockingCollider = overlap;
                }
                else if (blockingCollider == null)
                    blockingCollider = overlap;
            }
        }

        return !overlapsPlayer && blockingCollider == null;
    }

    // Recognize the player root, its children, and the suitcase collider for separate diagnostics.
    private bool IsPlayerOverlap(Collider overlap)
    {
        if (overlap == suitcaseCollider)
            return true;

        Transform playerTransform = player.transform;
        Transform overlapTransform = overlap.transform;
        return overlapTransform == playerTransform || overlapTransform.IsChildOf(playerTransform);
    }

    // Format a blocker name and layer for optional spawn diagnostics.
    private static string DescribeCollider(Collider collider)
    {
        return collider == null
            ? "none"
            : $"{collider.name} [{LayerMask.LayerToName(collider.gameObject.layer)}]";
    }

    // Return the CharacterController's bottom-center point, the location used by EnemyStrafe navigation.
    private static Vector3 ControllerFeet(CharacterController controller)
    {
        Vector3 feet = controller.bounds.center;
        feet.y = controller.bounds.min.y;
        return feet;
    }

    // Scale the controller radius into world units using its widest horizontal axis.
    private static float WorldControllerRadius(CharacterController controller)
    {
        float scaleX = Mathf.Abs(controller.transform.lossyScale.x);
        float scaleZ = Mathf.Abs(controller.transform.lossyScale.z);
        return controller.radius * Mathf.Max(scaleX, scaleZ);
    }

    // Disable nested spawners on a clone so the new follower cannot recursively create another horde.
    private static void DisableFollowerSpawners(EnemyTestSwing clone)
    {
        foreach (HordeSpawner nestedSpawner in
                 clone.GetComponentsInChildren<HordeSpawner>(true))
        {
            if (nestedSpawner != null)
                nestedSpawner.enabled = false;
        }
    }

    // Detect whether this scene component is part of another spawner's assigned follower prefab hierarchy.
    private bool IsAssignedFollowerPrefab()
    {
        foreach (HordeSpawner owner in FindObjectsByType<HordeSpawner>(
                     FindObjectsSortMode.None))
        {
            if (owner == null || owner == this || owner.enemyPrefab == null)
                continue;

            Transform prefabRoot = owner.enemyPrefab.transform;
            if (transform == prefabRoot || transform.IsChildOf(prefabRoot))
                return true;
        }

        return false;
    }
}
