using System.Collections;
using UnityEngine;
using UnityEngine.UI;

// Presents SuitcaseCombat's four live item slots as a rotating chamber HUD. It subscribes to completed attacks for
// animation but never owns or changes inventory or cooldown state; the stationary highlight marks the top
// position, which the selected gameplay slot reaches after each rotation.
public class SuitcaseChamberUI : MonoBehaviour
{
    // These are existing scene UI objects; their array order must match SuitcaseCombat's slot indices.
    [SerializeField] private SuitcaseCombat combat;
    [SerializeField] private Transform chamberRotor;
    // Paired arrays keep each background and icon synchronized with the same gameplay slot index.
    [SerializeField] private Image[] slotBackgrounds = new Image[4];
    [SerializeField] private Image[] elementIcons = new Image[4];
    // This image is expected to remain outside ChamberRotor so it does not rotate with the slots.
    [SerializeField] private Image activeSlotHighlight;
    [SerializeField] private Sprite missingIcon;
    // Rotation speed and visual-only alpha values; these never alter gameplay cooldown or slot state.
    [SerializeField, Min(0.01f)] private float rotationDuration = 0.15f;
    [SerializeField, Range(0f, 1f)] private float cooldownOpacity = 0.35f;
    [SerializeField, Range(0f, 1f)] private float missingSlotOpacity = 0.4f;

    private Color[] originalBackgroundColors;
    private Color[] originalIconColors;
    private Coroutine rotationRoutine;
    private int queuedRotations;
    private bool ready;

    // Validates the UI references, caches original image colors, and disables raycasts for display-only images.
    private void Awake()
    {
        if (combat == null || chamberRotor == null || activeSlotHighlight == null ||
            missingIcon == null || slotBackgrounds == null || elementIcons == null ||
            slotBackgrounds.Length != 4 || elementIcons.Length != 4)
        {
            Debug.LogError(
                "SuitcaseChamberUI requires combat, rotor, highlight, missing icon, and four slot/icon Images.",
                this
            );
            enabled = false;
            return;
        }

        originalBackgroundColors = new Color[4];
        originalIconColors = new Color[4];
        for (int i = 0; i < 4; i++)
        {
            if (slotBackgrounds[i] == null || elementIcons[i] == null)
            {
                Debug.LogError($"SuitcaseChamberUI slot {i} is not assigned.", this);
                enabled = false;
                return;
            }

            originalBackgroundColors[i] = slotBackgrounds[i].color;
            originalIconColors[i] = new Color(1f, 1f, 1f, elementIcons[i].color.a);
            elementIcons[i].color = originalIconColors[i];
            slotBackgrounds[i].raycastTarget = false;
            elementIcons[i].raycastTarget = false;
            elementIcons[i].preserveAspect = true;
        }

        activeSlotHighlight.raycastTarget = false;
        ready = true;
    }

    // Subscribe to completed sweeps and reconstruct visuals from the current gameplay state.
    private void OnEnable()
    {
        if (!ready)
            return;

        combat.SweepCompleted += QueueRotation;
        // Rebuild absolute rotor orientation from gameplay progress after an enable or scene reload.
        chamberRotor.localRotation = Quaternion.Euler(
            0f, 0f, -90f * combat.CompletedSweepCount
        );
        CounterRotateIcons();
        RefreshSlots();
    }

    // Remove the event subscription and stop queued animation when the HUD is disabled.
    private void OnDisable()
    {
        if (combat != null)
            combat.SweepCompleted -= QueueRotation;

        if (rotationRoutine != null)
        {
            StopCoroutine(rotationRoutine);
            rotationRoutine = null;
        }

        queuedRotations = 0;
    }

    // Refresh icons and opacity from SuitcaseCombat so dropped or recovered items appear immediately.
    private void Update()
    {
        RefreshSlots();
    }

    // Queue one quarter-turn for a completed sweep; separate events ensure rapid attacks each animate.
    private void QueueRotation(int completedSweepCount)
    {
        queuedRotations++;
        if (rotationRoutine == null)
            rotationRoutine = StartCoroutine(AnimateQueuedRotations());
    }

    // Animates queued clockwise quarter-turns using smooth-step interpolation and unscaled time.
    private IEnumerator AnimateQueuedRotations()
    {
        while (queuedRotations > 0)
        {
            queuedRotations--;
            Quaternion start = chamberRotor.localRotation;
            // Negative Z is clockwise in the HUD's screen-space coordinate system.
            Quaternion end = start * Quaternion.Euler(0f, 0f, -90f);
            float elapsed = 0f;
            float duration = Mathf.Max(0.01f, rotationDuration);

            while (elapsed < duration)
            {
                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                // Smooth-step eases angular velocity at the start and end of each turn.
                float eased = t * t * (3f - 2f * t);
                chamberRotor.localRotation = Quaternion.Slerp(start, end, eased);
                CounterRotateIcons();
                yield return null;
            }

            chamberRotor.localRotation = end;
            CounterRotateIcons();
        }

        rotationRoutine = null;
    }

    // Reads actual combat slots and displays missing or cooling-down items without mutating gameplay state.
    private void RefreshSlots()
    {
        for (int i = 0; i < 4; i++)
        {
            SuitcaseItem item = combat.GetItemAtSlot(i);
            Image icon = elementIcons[i];

            if (item == null)
            {
                // Empty slots keep their position but show the missing sprite and a dimmed background.
                icon.sprite = missingIcon;
                icon.color = WithAlpha(originalIconColors[i], originalIconColors[i].a);
                slotBackgrounds[i].color = WithAlpha(
                    originalBackgroundColors[i],
                    originalBackgroundColors[i].a * missingSlotOpacity
                );
                continue;
            }

            // A missing per-asset icon falls back visually without changing that asset or the inventory.
            icon.sprite = item.icon != null ? item.icon : missingIcon;
            float opacity = combat.IsSlotOnCooldown(i) ? cooldownOpacity : 1f;
            icon.color = WithAlpha(
                originalIconColors[i],
                originalIconColors[i].a * opacity
            );
            slotBackgrounds[i].color = originalBackgroundColors[i];
        }
    }

    // Keep icons upright in world rotation while ChamberRotor moves their parent slot positions.
    private void CounterRotateIcons()
    {
        foreach (Image icon in elementIcons)
            icon.rectTransform.rotation = Quaternion.identity;
    }

    // Return the original RGB color with the requested opacity.
    private static Color WithAlpha(Color color, float alpha)
    {
        color.a = alpha;
        return color;
    }
}
