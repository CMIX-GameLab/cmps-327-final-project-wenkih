using UnityEngine;

// Stores the authored settings and icon for one elemental suitcase item. SuitcaseCombat reads these shared asset
// values, while inventory slots and cooldown state stay on the player.
[CreateAssetMenu(menuName = "Suitcase/Item")]
public class SuitcaseItem : ScriptableObject
{
    // Selects the item's combat behavior. Keep the explicit integer values stable because Unity serializes them into
    // assets.
    public enum Move { Shock = 0, Wind = 1, Bomb = 2, Punch = 3 }

    // Shared settings used by more than one ability. Inspector Min and Range attributes constrain authoring values.
    public Move move;
    // Sprite shown for this item in the chamber HUD and inside its dropped orb.
    public Sprite icon;
    // Perfect-parry damage for Bomb, Shock and each Wind sweep hit. Punch has its own fields.
    [Min(0)] public float damage = 15f;
    // Ability query radius; Bomb uses it for splash and Shock uses it when no horde is available.
    [Min(0.1f)] public float range = 5f;
    // How long the suitcase remains in its parry flight before it starts landing.
    [Min(0.1f)] public float castTime = 0.8f;
    // Legacy serialized launch setting; active elemental combat code does not currently read this field.
    [Min(0)] public float launchSpeed = 6f;
    // Legacy serialized lift setting; active elemental combat code does not currently read this field.
    [Min(0)] public float lift = 2f;
    // Debuff duration used when a non-perfect block selects this item but cannot activate it.
    [Min(0)] public float minorDebuffSeconds = 0.4f;
    // Angular impulse shared by abilities that call EnemyImpact.ApplyImpact.
    [Min(0f)] public float abilityAngularImpulse = 3f;
    // Authored item color retained on the asset; dropped-orb tint is currently selected by SuitcaseCombat.
    public Color droppedOrbColor = Color.white;

    // Shock chooses a proportion of the attacker's living horde, or nearby enemies when there is no horde.
    [Header("Shock")]
    [Range(0f, 1f)] public float shockTargetProportion = 0.5f;
    [Min(0f)] public float shockStunSeconds = 1.25f;
    [Min(0f)] public float heldShockDamage = 15f;

    // Bomb projectile and blast values are read by SuitcaseCombat and passed to each spawned SuitcaseBomb.
    [Header("Bomb - Perfect Parry")]
    public SuitcaseBomb bombPrefab;
    [Min(0.1f)] public float projectileSpeed = 14f;
    [Range(0f, 1f)] public float splashDamageFraction = 0.4f;
    [Min(0f)] public float explosionMagnitude = 6f;
    [Min(0f)] public float bombHomingDuration = 0.45f;
    [Min(0f)] public float bombHomingTurnRate = 270f;
    [Min(0f)] public float bombAngularImpulse = 6f;

    // Held Bomb uses a forward cone to push enemies and applies recoil to the player.
    [Header("Bomb - Held Block")]
    [Min(0.1f)] public float blockRange = 2.5f;
    [Range(1f, 90f)] public float blockHalfAngle = 35f;
    [Min(0f)] public float blockEnemyPush = 3f;
    // Default zero preserves the original knockback-only held Bomb; increase this to make it deal damage.
    [Min(0f)] public float heldBombDamage = 0f;
    [Min(0f)] public float blockPlayerRecoil = 2.5f;

    // Perfect-parry Wind sweeps a moving damage area; the held gust uses its own range and width below.
    [Header("Wind - Perfect Parry")]
    public Vector3 windTravelDirection = Vector3.forward;
    [Min(0.1f)] public float windTravelDistance = 5f;
    [Min(0.1f)] public float windTravelSpeed = 5f;
    [Min(0.1f)] public float windSliceRadius = 1.8f;
    // Serialized for tuning compatibility; the current Wind sweep does not read this interval.
    [Min(0.05f)] public float windTickInterval = 0.2f;
    [Min(0f)] public float windKnockback = 4f;

    [Header("Wind - Held Block")]
    [Min(0.1f)] public float heldGustRange = 3f;
    [Min(0.1f)] public float heldGustHalfWidth = 0.8f;
    [Min(0f)] public float heldGustDamage = 3f;
    [Min(0f)] public float heldGustKnockback = 8f;

    // Punch uses separate box dimensions, damage, and force for held blocks and perfect parries.
    [Header("Punch - Perfect Parry")]
    public Vector3 perfectPunchHitboxSize = new Vector3(5f, 3f, 3f);
    [Min(0f)] public float perfectPunchDamage = 35f;
    [Min(0f)] public float perfectPunchForce = 18f;

    [Header("Punch - Held Block")]
    public Vector3 heldPunchHitboxSize = new Vector3(2.5f, 1.5f, 1.5f);
    [Min(0f)] public float heldPunchDamage = 12f;
    [Min(0f)] public float heldPunchForce = 7f;
}

