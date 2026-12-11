using System;
using UnityEngine;
using UnityEngine.InputSystem;

// Reads player movement and parry actions, then moves the player with a CharacterController. SuitcaseCombat
// supplies guard state; this component supplies perfect-parry timing, dodge invulnerability, and recoil.
// Unity adds a CharacterController if the player doesn't already have one.
[RequireComponent(typeof(CharacterController))]
// Runs before SuitcaseCombat so this frame's movement, guard, and dodge state are established first.
[DefaultExecutionOrder(-100)]
public class PlayerMovement : MonoBehaviour
{
    // Assign Main Camera, the one with the Cinemachine Brain.
    [SerializeField] private Transform cameraTransform;

    // Maximum walking speed in Unity units per second.
    [SerializeField] private float walkSpeed = 5f;

    // Assign the Move action that receives WASD and left-stick input.
    [SerializeField] private InputActionReference moveAction;

    // Holds the parry collider reference for when you wire up parrying.
    public GameObject parryCollider;
    [SerializeField] private InputActionReference parryAction;
    [SerializeField] private Transform facingPivot;
    [SerializeField] private float frontYawOffset = 0f;
    [SerializeField] private float perfectParryWindow = 0.12f;

    [SerializeField, Min(0.1f)] private float recoilDeceleration = 12f;
    private Vector3 recoilVelocity;

    [Header("Player Health")]
    // The maximum is authored in the Inspector; current health changes only through TakeDamage.
    [SerializeField, Min(1f)] private float maximumHealth = 100f;
    [SerializeField] private bool showHealthBar = true;
    public float MaximumHealth => Mathf.Max(1f, maximumHealth);
    public float CurrentHealth { get; private set; }
    public bool IsDead { get; private set; }
    public event Action<float, float> HealthChanged;
    public event Action Died;

    // Apply one real unblocked hit. Item-loss protection is separate from health damage.
    public bool TakeDamage(float damage, Vector3 attackerPosition)
    {
        if (IsDead || IsInvincible || damage <= 0f)
            return false;

        // Eject the item before death freezes combat, even when this is the final hit.
        if (suitcaseCombat != null)
            suitcaseCombat.DropSelectedItem(attackerPosition);

        CurrentHealth = Mathf.Max(0f, CurrentHealth - damage);
        IsDead = CurrentHealth <= 0f;
        if (IsDead)
        {
            recoilVelocity = Vector3.zero;
            dashEnd = safeUntil = perfectParryEndsAt = Time.time;
            if (suitcaseCombat != null)
                suitcaseCombat.StopForDeath();
        }
        HealthChanged?.Invoke(CurrentHealth, MaximumHealth);
        if (IsDead)
            Died?.Invoke();
        return true;
    }

    // Add a horizontal push that Update gradually slows before combining it with player movement.
    // Vertical movement stays under the CharacterController's gravity handling.
    public void ApplyRecoil(Vector3 velocity)
    {
        recoilVelocity = Vector3.ProjectOnPlane(velocity, Vector3.up);
    }

    private InputAction activeParryAction;
    private float perfectParryEndsAt;

    public SuitcaseCombat suitcaseCombat;
    public float dashSpeed = 11f, dashDuration = .24f, steerDegrees = 100f;
    [Min(0)] public int invincibleFrames = 10;
    float dashEnd, safeUntil;
    Vector3 dashDir;
    // True while the dash's temporary invulnerability deadline has not expired.
    public bool IsInvincible => Time.time < safeUntil;
    // True while the suitcase is held and the configured parry action remains pressed.
    public bool IsParryHeld => !IsDead && suitcaseCombat != null && suitcaseCombat.Held && activeParryAction?.IsPressed() == true;

    // True only during the short timing window opened by the initial parry-button press.
    public bool IsPerfectParryActive =>
    IsParryHeld && Time.time < perfectParryEndsAt;

    private CharacterController controller;
    private InputAction activeMoveAction;
    private float verticalSpeed;

    // Cache the required CharacterController and verify that SuitcaseCombat shares the player object.
    private void Awake()
    {
        controller = GetComponent<CharacterController>();
        CurrentHealth = MaximumHealth;

        if (!TryGetComponent(out suitcaseCombat))
        {
            Debug.LogError(
                "PlayerMovement needs SuitcaseCombat on the same player GameObject.",
                this
            );
            enabled = false;
        }
    }
    // Add the camera-facing player bar at runtime so no Canvas setup is needed.
    private void Start()
    {
        if (showHealthBar && GetComponent<CombatHealthBar>() == null)
            gameObject.AddComponent<CombatHealthBar>();
    }

    // Resolves and enables the configured input actions. Missing movement or camera references disable this component
    // rather than allowing Update to throw every frame.
    private void OnEnable()
    {
        // Resolve the Inspector reference to the action we can read and enable.
        InputAction action = moveAction != null ? moveAction.action : null;

        if (action == null)
        {
            Debug.LogError("PlayerMovement: Assign a valid Move Action in the Inspector.", this);
        }

        if (cameraTransform == null)
        {
            Debug.LogError("PlayerMovement: Assign Main Camera to Camera Transform.", this);
        }

        // Stop Update from running with missing references and throwing every frame.
        if (action == null || cameraTransform == null)
        {
            enabled = false;
            return;
        }

        activeMoveAction = action;
        activeMoveAction.Enable();
        // Enable the parry binding so keyboard, mouse, or gamepad can drive it.
        activeParryAction = parryAction != null ? parryAction.action : null;
        activeParryAction?.Enable();
    }

    // Disable the actions enabled by this component and clear timing state when it stops running.
    private void OnDisable()
    {
        // Stop listening for movement when this component is disabled.
        // The null check also covers setup failing before the action was enabled.
        activeMoveAction?.Disable();
        activeMoveAction = null;
        activeParryAction?.Disable();
        activeParryAction = null;
        perfectParryEndsAt = 0f;
    }

    // Converts camera-relative input into controller movement, applies manual gravity and recoil, and manages parry
    // timing and dash invincibility. CharacterController.Move expects a displacement, so velocity is multiplied
    // by the frame duration before it is applied.
    private void Update()
    {
        // Keep the player object alive for the camera and HUD, but stop all controls after death.
        if (IsDead)
            return;

        // X is left/right and Y is forward/back.
        Vector2 input = activeMoveAction.ReadValue<Vector2>();

        // Cap diagonal input at full speed while preserving partial stick tilt.
        input = Vector2.ClampMagnitude(input, 1f);

        // Flatten the camera's forward direction so looking up or down
        // doesn't make the player move vertically.
        Vector3 forward = Vector3.ProjectOnPlane(
            cameraTransform.forward, Vector3.up
        ).normalized;

        // Open the perfect-parry window once, at the start of the hold.
        // A press starts a short perfect-parry window while guarding; otherwise it starts an invincible dash.
        if (activeParryAction?.WasPressedThisFrame() == true)
        {
            if (suitcaseCombat.Held)
                perfectParryEndsAt = Time.time + perfectParryWindow;
            else if (Time.time >= dashEnd)
            {
                Vector3 toward = suitcaseCombat.suitcase.position - transform.position;
                dashDir = Vector3.Cross(Vector3.up,forward)*input.x + forward*input.y;
                if (dashDir.sqrMagnitude < .001f)
                    dashDir = Vector3.ProjectOnPlane(toward,Vector3.up);
                dashDir = dashDir.normalized;
                dashEnd = Time.time + dashDuration;
                // This converts legacy 60 Hz invincibility frames to seconds; it does not depend on frame rate.
                safeUntil = Time.time + invincibleFrames / 60f;
            }
        }

        // Keep the suitcase pointed along the camera's aim while guarding.
        if (IsParryHeld && facingPivot != null && forward.sqrMagnitude > 0.001f)
        {
            facingPivot.rotation =
                Quaternion.LookRotation(forward, Vector3.up) *
                Quaternion.Euler(0f, frontYawOffset, 0f);
        }

        // Build a matching right direction, then convert input to world-space movement.
        // Cross products create a horizontal right axis perpendicular to camera-forward.
        Vector3 right = Vector3.Cross(Vector3.up, forward);
        Vector3 walkVelocity = (right * input.x + forward * input.y) * walkSpeed;

        // Rotate the stored dash direction toward current input by a bounded angle each frame.
        if (Time.time < dashEnd)
        {
            if (walkVelocity.sqrMagnitude > .001f)
                dashDir = Vector3.RotateTowards(dashDir,walkVelocity.normalized,
                    steerDegrees*Mathf.Deg2Rad*Time.deltaTime,0f);
            walkVelocity = dashDir*dashSpeed;
        }

        // Reset accumulated fall speed on landing. A small downward speed
        // helps maintain ground contact while walking.
        if (controller.isGrounded && verticalSpeed < 0f)
        {
            verticalSpeed = -2f;
        }

        // Apply gravity manually so the player falls when walking off a ledge.
        // Gravity is integrated here because CharacterController does not simulate Rigidbody gravity.
        verticalSpeed += Physics.gravity.y * Time.deltaTime;

        // Combine walking and falling. Move takes the distance for this frame,
        // so multiply velocity by the time elapsed since the last frame.
        Vector3 velocity = walkVelocity + recoilVelocity + Vector3.up * verticalSpeed;
        controller.Move(velocity * Time.deltaTime);

        recoilVelocity = Vector3.MoveTowards(
            recoilVelocity, Vector3.zero, recoilDeceleration * Time.deltaTime
        );
    }
}