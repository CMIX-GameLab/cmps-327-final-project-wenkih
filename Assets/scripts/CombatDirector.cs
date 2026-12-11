using System.Collections.Generic;
using UnityEngine;

// Limits concurrent enemy attacks by granting a small number of attack tokens. EnemyTestSwing requests and
// releases tokens; EnemyImpact prevents incapacitated enemies from receiving them.
public class CombatDirector : MonoBehaviour
{
    // At most this many enemies may hold tokens and execute attacks at once.
    [SerializeField, Min(1)] private int maxAttackers = 1;

    // waiting preserves request order; holders records current attack permission.
    private readonly List<EnemyTestSwing> waiting = new List<EnemyTestSwing>();
    private readonly HashSet<EnemyTestSwing> holders = new HashSet<EnemyTestSwing>();

    // Queue this enemy for an attack token; grant one when capacity is free and it reaches the front.
    // Repeated requests from a current holder do not add duplicate tokens.
    // Returns true while the enemy holds a token.
    public bool TryAcquire(EnemyTestSwing enemy)
    {
        if (!isActiveAndEnabled || enemy == null || !enemy.isActiveAndEnabled)
        {
            Release(enemy);
            return false;
        }

        EnemyImpact impact = enemy.GetComponent<EnemyImpact>();
        if (impact == null || !impact.CanAcquireAttackToken)
        {
            Release(enemy);
            return false;
        }

        if (holders.Contains(enemy))
            return true;

        if (!waiting.Contains(enemy))
            waiting.Add(enemy);

        // The first enemy in line gets the next available token, avoiding simultaneous attack piles.
        if (holders.Count >= maxAttackers || waiting[0] != enemy)
            return false;

        waiting.RemoveAt(0);
        holders.Add(enemy);
        return true;
    }

    // Remove an enemy from both the waiting queue and active holders; safe to call more than once.
    public void Release(EnemyTestSwing enemy)
    {
        // Safe whether the enemy was waiting, attacking, or already removed.
        waiting.Remove(enemy);
        holders.Remove(enemy);
    }
}