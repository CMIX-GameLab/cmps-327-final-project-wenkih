using UnityEngine;
using UnityEngine.UI;

// Builds a small world-space Canvas for a player or enemy and reads health from that actor.
// No UI collider, input handler, or separate health value is created.
public class CombatHealthBar : MonoBehaviour
{
    [SerializeField, Min(0f)] private float enemyVisibleSeconds = 4f;
    [SerializeField] private float enemyHeightOffset = 0.35f;
    [SerializeField] private float playerSideOffset = 0.85f;

    private PlayerMovement player;
    private EnemyImpact enemy;
    private CharacterController controller;
    private Camera viewCamera;
    private GameObject canvasObject;
    private RectTransform fill;
    private Text hpText;
    private float visibleUntil;
    private bool receivedDamage;

    private void Awake()
    {
        player = GetComponent<PlayerMovement>();
        enemy = GetComponent<EnemyImpact>();
        controller = GetComponent<CharacterController>();
    }

    private void OnEnable()
    {
        // Subscriptions only receive health changes; the health-owning scripts still apply the damage.
        if (player != null) player.HealthChanged += OnHealthChanged;
        if (enemy != null) enemy.HealthChanged += OnHealthChanged;
    }

    private void Start()
    {
        if (player == null && enemy == null)
        {
            enabled = false;
            return;
        }
        BuildBar();
        UpdateFill(player != null ? player.CurrentHealth : enemy.CurrentHealth,
                   player != null ? player.MaximumHealth : enemy.MaximumHealth);
        canvasObject.SetActive(player != null || receivedDamage);
    }

    private void OnDisable()
    {
        if (player != null) player.HealthChanged -= OnHealthChanged;
        if (enemy != null) enemy.HealthChanged -= OnHealthChanged;
        if (canvasObject != null) canvasObject.SetActive(false);
    }

    private void OnDestroy()
    {
        if (canvasObject != null) Destroy(canvasObject);
    }

    // Create the canvas as a separate world object so it does not inherit an enemy's tumbling rotation or scale.
    private void BuildBar()
    {
        bool vertical = player != null;
        canvasObject = new GameObject(gameObject.name + " Health Bar", typeof(RectTransform), typeof(Canvas));
        Canvas canvas = canvasObject.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        RectTransform root = canvasObject.GetComponent<RectTransform>();
        root.sizeDelta = vertical ? new Vector2(23f, 110f) : new Vector2(110f, 12f);
        root.localScale = Vector3.one * 0.012f;
        RectTransform background = Panel("Background", root, new Color(0.08f, 0.08f, 0.08f, 0.9f));
        background.offsetMin = background.offsetMax = Vector2.zero;
        RectTransform inner = Panel("Bar", background, new Color(0.18f, 0.18f, 0.18f, 0.9f));
        inner.offsetMin = new Vector2(2f, 2f);
        inner.offsetMax = new Vector2(-2f, -2f);
        fill = Panel("Fill", inner, vertical ? new Color(0.16f, 0.88f, 0.38f) : new Color(0.95f, 0.19f, 0.19f));
        fill.offsetMin = fill.offsetMax = Vector2.zero;

        if (vertical)
        {
            GameObject textObject = new GameObject("HP", typeof(RectTransform), typeof(Text), typeof(Outline));
            textObject.transform.SetParent(root, false);
            RectTransform textRect = textObject.GetComponent<RectTransform>();
            textRect.anchorMin = textRect.anchorMax = new Vector2(0.5f, 1f);
            textRect.anchoredPosition = new Vector2(0f, 12f);
            textRect.sizeDelta = new Vector2(100f, 30f);
            hpText = textObject.GetComponent<Text>();
            hpText.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            hpText.fontSize = 14;
            hpText.alignment = TextAnchor.MiddleCenter;
            hpText.color = Color.white;
            hpText.raycastTarget = false;
            textObject.GetComponent<Outline>().effectColor = Color.black;
        }
    }

    private static RectTransform Panel(string name, RectTransform parent, Color color)
    {
        GameObject part = new GameObject(name, typeof(RectTransform), typeof(Image));
        RectTransform rect = part.GetComponent<RectTransform>();
        rect.SetParent(parent, false);
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        Image image = part.GetComponent<Image>();
        image.color = color;
        image.raycastTarget = false;
        return rect;
    }

    // Reset the timer only when EnemyImpact reports actual health loss, not when a zero-damage stagger occurs.
    private void OnHealthChanged(float current, float maximum)
    {
        receivedDamage = true;
        visibleUntil = Time.time + enemyVisibleSeconds;
        UpdateFill(current, maximum);
        if (canvasObject != null)
            canvasObject.SetActive(player != null || current > 0f);
    }

    private void UpdateFill(float current, float maximum)
    {
        if (fill == null) return;
        // Change the anchored size by the health fraction; player fills vertically, enemy horizontally.
        float ratio = Mathf.Clamp01(current / Mathf.Max(1f, maximum));
        fill.anchorMax = player != null ? new Vector2(1f, ratio) : new Vector2(ratio, 1f);
        fill.offsetMin = fill.offsetMax = Vector2.zero;
        if (hpText != null) hpText.text = $"{Mathf.CeilToInt(current)}/{Mathf.CeilToInt(maximum)}";
    }

    private void LateUpdate()
    {
        if (canvasObject == null) return;
        bool visible = player != null ||
                       (enemy != null && !enemy.IsDefeated && receivedDamage && Time.time < visibleUntil);
        canvasObject.SetActive(visible);
        if (!visible) return;

        if (viewCamera == null) viewCamera = Camera.main;
        if (viewCamera == null) return;
        if (player != null)
        {
            Vector3 center = controller != null ? controller.bounds.center : transform.position + Vector3.up;
            canvasObject.transform.position = center + viewCamera.transform.right * playerSideOffset;
        }
        else canvasObject.transform.position = enemy.HealthBarAnchor + Vector3.up * enemyHeightOffset;

        // Match the camera's rotation instead of inheriting the actor's rotation.
        canvasObject.transform.rotation = viewCamera.transform.rotation;
    }
}
