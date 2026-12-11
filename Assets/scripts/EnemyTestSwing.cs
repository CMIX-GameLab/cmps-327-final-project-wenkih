using System.Collections;
using UnityEngine;

// Coordinates one enemy's scheduled attack loop, hitbox, and attack-token requests. EnemyStrafe supplies approach
// and lunge movement, CombatDirector limits simultaneous attacks, and PlayerMovement with SuitcaseCombat resolve
// guard, dodge, and item-loss outcomes.
[RequireComponent(typeof(EnemyImpact))]
public class EnemyTestSwing : MonoBehaviour
{
    // Scene references used by the hit query and shared attack-token queue.
    [Header("References")]
    [SerializeField] private BoxCollider hitbox;
    [SerializeField] private PlayerMovement player;
    [SerializeField] private Collider suitcaseCollider;
    [SerializeField] private CombatDirector director;

    // Scheduled attempts keep enemies circling; close-range reactions can request an earlier turn.
    [Header("Scheduled Attack")]
    [Tooltip("How often this enemy requests a turn while circling. At 10, it requests after 6 seconds.")]
    [SerializeField, Range(1f, 30f)] private float attacksPerMinute = 10f;

    [Tooltip("Seconds the token holder can spend approaching before giving up its turn.")]
    [SerializeField, Min(0.1f)] private float approachTimeout = 3f;

    [Header("Close-Range Reaction")]
    [Tooltip("Chance to request an early attack when the player is inside the reaction zone.")]
    [SerializeField, Range(0f, 1f)] private float reactionChance = 0.9f;

    [SerializeField, Min(0f)] private float minAttackDelay = 0.8f;
    [SerializeField, Min(0f)] private float maxAttackDelay = 1.6f;

    // Inspector-authored warning, active-hit, and lunge timing for a single attack.
    [System.Serializable]
    private class AttackSettings
    {
        [Min(0f)] public float windup = 0.6f;
        [Min(0.01f)] public float activeTime = 0.15f;
        [Min(0.01f)] public float lungeDistance = 0.75f;
        [Min(0.01f)] public float lungeSpeed = 3f;
    }

    [SerializeField] private AttackSettings attack = new AttackSettings();
    [SerializeField, Min(0f)] private float attackDamage = 10f;

    // Read the room gate every time so crossing the doorway cancels attacks even during windup.
    public bool CanEngage => player != null && !player.IsDead &&
        (Horde == null || Horde.Encounter == null || Horde.Encounter.CanFight);

    private EnemyStrafe enemyStrafe;
    private EnemyImpact impact;
    private bool hasStarted;
    // The horde this enemy belongs to, used by Shock to select members of the same mini-horde.
    public HordeSpawner Horde { get; private set; }

    // Called by HordeSpawner for its leader and followers to connect player, guard, director, and horde state. If
    // membership changes, unregister from the previous horde before joining the new one.
    public void Initialize(
        PlayerMovement targetPlayer,
        Collider targetSuitcase,
        CombatDirector combatDirector,
        HordeSpawner horde = null)
    {
        player = targetPlayer;
        suitcaseCollider = targetSuitcase;
        director = combatDirector;

        if (Horde != null && Horde != horde)
            Horde.UnregisterMember(this);

        Horde = horde;
        impact = GetComponent<EnemyImpact>();
        if (Horde != null && impact != null && !impact.IsDefeated &&
            gameObject.activeInHierarchy)
            Horde.RegisterMember(this);

        enemyStrafe = GetComponent<EnemyStrafe>();

        if (enemyStrafe != null && player != null)
            enemyStrafe.SetTarget(player.transform);
    }

    // Start the first attack loop after Unity has completed component initialization.
    private void Start()
    {
        hasStarted = true;
        StartSwingLoop();
    }

    // Rejoin a living horde and restart the loop after impact recovery re-enables this component.
    private void OnEnable()
    {
        if (Horde != null)
        {
            if (impact == null)
                impact = GetComponent<EnemyImpact>();

            if (impact != null && !impact.IsDefeated)
                Horde.RegisterMember(this);
        }

        // Start handles the first activation after the spawner assigns references.
        // Later activations restart the loop that OnDisable stopped.
        if (hasStarted)
            StartSwingLoop();
    }

    // Validate combat dependencies and start a fresh token-request coroutine for this enemy.
    private void StartSwingLoop()
    {
        enemyStrafe = GetComponent<EnemyStrafe>();
        impact = GetComponent<EnemyImpact>();

        if (impact == null)
        {
            if (director != null)
                director.Release(this);
            Debug.LogError(
                "EnemyTestSwing requires EnemyImpact on the same enemy.",
                this
            );
            return;
        }

        if (!impact.CanAcquireAttackToken)
        {
            if (director != null)
                director.Release(this);
            return;
        }

        if (hitbox == null || player == null || suitcaseCollider == null ||
            director == null || enemyStrafe == null || !enemyStrafe.isActiveAndEnabled)
        {
            Debug.LogError(
                "Assign Hitbox, Player, Suitcase Collider, and Director, and enable EnemyStrafe.",
                this
            );
            return;
        }

        StartCoroutine(SwingLoop());
    }

    // Stop attacks, hide the hitbox, cancel movement phases, and release queued or held tokens.
    private void OnDisable()
    {
        StopAllCoroutines();

        if (hitbox != null)
            hitbox.gameObject.SetActive(false);

        if (enemyStrafe != null)
        {
            enemyStrafe.SetTokenApproach(false);
            enemyStrafe.StopLunge();
        }

        // This enemy might be waiting in line or already holding the token.
        if (director != null)
            director.Release(this);
    }

    // Remove this enemy from its horde when its component is permanently destroyed.
    private void OnDestroy()
    {
        if (Horde != null)
            Horde.UnregisterMember(this);
    }

    // Stop this enemy's attack during impact or stun: release its token, cancel lunge movement, and disable its loop
    // until EnemyImpact determines that combat movement and attacks may resume.
    public void SuspendForImpact()
    {
        if (director != null)
            director.Release(this);

        if (enemyStrafe == null)
            enemyStrafe = GetComponent<EnemyStrafe>();

        if (enemyStrafe != null)
        {
            enemyStrafe.SetTokenApproach(false);
            enemyStrafe.StopLunge();
        }

        if (enabled)
            enabled = false;
    }

    // Request scheduled or close-range turns while circling, approach under a token, then attack or time out. All exit
    // paths release the token so the next waiting enemy can act.
    private IEnumerator SwingLoop()
    {
        Renderer hitboxRenderer = hitbox.GetComponent<Renderer>();
        hitbox.gameObject.SetActive(false);

        float circlingTime = 0f;
        float nextReactionAt = 0f;
        bool reactionRequested = false;
        bool queued = false;

        while (true)
        {
            if (impact == null || !impact.CanAcquireAttackToken)
            {
                director.Release(this);
                yield break;
            }

            if (!CanEngage)
            {
                CancelEncounterAttack();
                queued = false;
                reactionRequested = false;
                circlingTime = 0f;
                yield return null;
                continue;
            }

            if (!enemyStrafe.IsStrafing)
            {
                if (queued)
                    director.Release(this);

                queued = false;
                reactionRequested = false;
                circlingTime = 0f;

                yield return null;
                continue;
            }

            // Circling long enough guarantees a request for an attack turn.
            circlingTime += Time.deltaTime;
            // Convert an authored rate in attacks per minute into an interval measured in seconds.
            float attackInterval = 60f / Mathf.Max(1f, attacksPerMinute);
            bool scheduledAttackDue = circlingTime >= attackInterval;

            // Walking into this enemy's zone can trigger an earlier request.
            if (!enemyStrafe.InReactionZone)
            {
                reactionRequested = false;
            }
            else if (!reactionRequested && Time.time >= nextReactionAt)
            {
                // Random.value turns reactionChance into a direct probability for an early request.
                reactionRequested =
                    reactionChance >= 1f || Random.value < reactionChance;

                nextReactionAt = Time.time + WindowDelay();
            }

            if (!scheduledAttackDue && !reactionRequested)
            {
                // Cancel an early request if the player backs out of the zone.
                if (queued)
                {
                    director.Release(this);
                    queued = false;
                }

                yield return null;
                continue;
            }

            if (!director.TryAcquire(this))
            {
                // TryAcquire keeps our queue position. Continue circling.
                queued = true;
                yield return null;
                continue;
            }

            // From here until Release(), this enemy owns an attack token.
            queued = false;

            if (!enemyStrafe.InReactionZone)
            {
                enemyStrafe.SetTokenApproach(true);
                float deadline = Time.time + approachTimeout;

                // Retain this token only during a bounded approach; stun, disable, or timeout cancels the attempt.
                while (enemyStrafe.isActiveAndEnabled &&
                       CanEngage && impact.CanAcquireAttackToken &&
                       !enemyStrafe.InReactionZone &&
                       Time.time < deadline)
                {
                    yield return null;
                }

                enemyStrafe.SetTokenApproach(false);
            }

            // A close-range reaction skips the approach.
            // A timed-out approach skips the attack and frees the token.
            if (CanEngage && impact.CanAcquireAttackToken &&
                enemyStrafe.isActiveAndEnabled && enemyStrafe.InReactionZone)
                yield return PerformAttack(attack, hitboxRenderer);

            director.Release(this);

            circlingTime = 0f;
            reactionRequested = false;
            nextReactionAt = Time.time + WindowDelay();

            yield return null;
        }
    }

    // Clear the visible hitbox and return the token without disabling the enemy's impact recovery.
    private void CancelEncounterAttack()
    {
        if (hitbox != null)
        {
            hitbox.enabled = false;
            hitbox.gameObject.SetActive(false);
        }
        if (enemyStrafe != null)
        {
            enemyStrafe.SetTokenApproach(false);
            enemyStrafe.StopLunge();
        }
        if (director != null)
            director.Release(this);
    }

    // Choose the next close-range reaction delay within the configured minimum and maximum.
    private float WindowDelay()
    {
        float minimum = Mathf.Max(0.05f, minAttackDelay);
        return Random.Range(minimum, Mathf.Max(minimum, maxAttackDelay));
    }

    // Show a non-colliding windup, enable active hit frames, lunge once toward the sampled player position, and retain
    // the attack token until the active window and remaining lunge finish.
    private IEnumerator PerformAttack(AttackSettings settings, Renderer hitboxRenderer)
    {
        // Yellow windup: stop movement and display the hitbox with collision off.
        enemyStrafe.BeginWindup();
        hitbox.enabled = false;
        hitbox.gameObject.SetActive(true);

        if (hitboxRenderer != null)
            hitboxRenderer.material.color = Color.yellow;

        // Check every frame during the warning rather than waiting unconditionally for the whole windup.
        float windupEndsAt = Time.time + settings.windup;
        while (Time.time < windupEndsAt)
        {
            if (!CanEngage)
            {
                CancelEncounterAttack();
                yield break;
            }
            yield return null;
        }
        if (!CanEngage)
        {
            CancelEncounterAttack();
            yield break;
        }

        float distance = Mathf.Max(0.01f, settings.lungeDistance);
        float speed = Mathf.Max(0.01f, settings.lungeSpeed);
        // Distance divided by speed gives the lunge's travel duration in seconds.
        float lungeDuration = Mathf.Max(0.01f, distance / speed);

        // Aim once when the box turns red. The player can dodge the lunge.
        if (hitboxRenderer != null)
            hitboxRenderer.material.color = Color.red;

        hitbox.enabled = true;
        enemyStrafe.StartLunge(player.transform.position, distance, lungeDuration);

        float hitEndsAt = Time.time + Mathf.Max(0.01f, settings.activeTime);
        float lungeEndsAt = Time.time + lungeDuration;

        // Resolve at most one hit or parry during the active frames.
        bool resultLogged = false;

        while (Time.time < hitEndsAt)
        {
            if (!CanEngage)
            {
                CancelEncounterAttack();
                yield break;
            }
            if (!resultLogged)
                resultLogged = TryResolveHit();

            yield return null;
        }

        hitbox.gameObject.SetActive(false);

        // Keep the token until the remaining lunge movement finishes.
        while (Time.time < lungeEndsAt)
        {
            if (!CanEngage)
            {
                CancelEncounterAttack();
                yield break;
            }
            yield return null;
        }

        enemyStrafe.StopLunge();
    }

    // Query the active hitbox and resolve at most one parry, dodge, or body hit during this attack. Suitcase contact
    // has priority when the guard and player body overlap simultaneously.
    private bool TryResolveHit()
    {
        if (!CanEngage) return false;
        Transform box = hitbox.transform;
        Vector3 scale = box.lossyScale;

        // Convert the mini-cube's size to world-space half-extents.
        // Scale the collider's local dimensions to world-space half-extents for the overlap query.
        Vector3 halfSize = Vector3.Scale(
            hitbox.size,
            new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z))
        ) * 0.5f;

        // The lunge moved transforms this frame; synchronize them before querying the physics scene.
        Physics.SyncTransforms();

        Collider[] contacts = Physics.OverlapBox(
            box.TransformPoint(hitbox.center),
            halfSize,
            box.rotation,
            Physics.AllLayers,
            QueryTriggerInteraction.Collide
        );

        bool touchedSuitcase = false;
        bool touchedPlayer = false;

        foreach (Collider contact in contacts)
        {
            if (contact == suitcaseCollider)
                touchedSuitcase = true;
            else if (contact.transform == player.transform ||
                     contact.transform.IsChildOf(player.transform))
                touchedPlayer = true;
        }

        // Give the suitcase priority when guard and body overlap together.
        // Check guard first so a simultaneous guard/body overlap resolves as a parry instead of item loss.
        if (touchedSuitcase && player.IsParryHeld)
        {
            bool perfect = player.IsPerfectParryActive;
            Debug.Log(perfect ? "Perfect Parry" : "Held Parry", this);
            player.suitcaseCombat.Parried(GetComponent<EnemyImpact>(), perfect);
            return true;
        }

        if (touchedPlayer)
        {
            if (player.IsInvincible)
            {
                Debug.Log("Dodged", this);
            }
            else
            {
                Debug.Log("Hit", this);
                // Health owns item ejection too, so this one resolved hit cannot drop twice.
                player.TakeDamage(attackDamage, transform.position);
            }
            return true;
        }

        return false;
    }
}