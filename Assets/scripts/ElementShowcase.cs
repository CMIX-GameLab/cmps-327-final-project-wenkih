using UnityEngine;

// Creates a decorative elemental orb above a pedestal from the actual item asset and shared glass material.
// Unlike DroppedSuitcaseItem, it never owns inventory, collides, or deals damage.
public class ElementShowcase : MonoBehaviour
{
    [SerializeField] private SuitcaseItem item;
    [SerializeField] private Material glassMaterial;
    [SerializeField] private Color tint = Color.white;
    [SerializeField, Range(0f, 1f)] private float glassOpacity = 0.25f;
    [SerializeField, Range(0f, 1f)] private float glassSmoothness = 0.9f;
    [SerializeField, Min(0.1f)] private float orbDiameter = 0.8f;
    [SerializeField, Min(0f)] private float heightAbovePedestal = 0.55f;
    [SerializeField, Min(0f)] private float bobAmplitude = 0.12f;
    [SerializeField, Min(0f)] private float bobSpeed = 1.8f;
    [SerializeField, Range(0.1f, 1f)] private float iconDiameterFraction = 0.65f;

    private GameObject orb;
    private SpriteRenderer icon;
    private Camera viewCamera;
    private Vector3 center;

    private void Start()
    {
        if (item == null || item.icon == null || glassMaterial == null)
        {
            Debug.LogError("ElementShowcase needs an item icon and the OrbGlass material.", this);
            return;
        }
        Renderer pedestal = GetComponent<Renderer>();
        center = pedestal != null ? pedestal.bounds.center : transform.position;
        center.y = (pedestal != null ? pedestal.bounds.max.y : transform.position.y) + heightAbovePedestal;

        // Keep the orb at its requested world size instead of inheriting the pedestal's non-uniform cube scale.
        orb = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        orb.name = item.move + " Display Orb";
        Collider collider = orb.GetComponent<Collider>();
        collider.enabled = false;
        Destroy(collider);
        orb.transform.position = center;
        orb.transform.localScale = Vector3.one * orbDiameter;

        Renderer glass = orb.GetComponent<Renderer>();
        glass.sharedMaterial = glassMaterial;
        MaterialPropertyBlock properties = new MaterialPropertyBlock();
        Color color = tint;
        color.a = glassOpacity;
        properties.SetColor("_BaseColor", color);
        properties.SetColor("_Color", color);
        properties.SetFloat("_Smoothness", glassSmoothness);
        glass.SetPropertyBlock(properties);

        GameObject iconObject = new GameObject(item.move + " Icon", typeof(SpriteRenderer));
        iconObject.transform.SetParent(orb.transform, false);
        icon = iconObject.GetComponent<SpriteRenderer>();
        icon.sprite = item.icon;
        icon.sortingOrder = glass.sortingOrder + 1;
        // Normalize by the widest sprite dimension so differently sized icons fit the same sphere.
        float spriteDiameter = Mathf.Max(item.icon.bounds.size.x, item.icon.bounds.size.y);
        icon.transform.localScale = Vector3.one * (iconDiameterFraction / Mathf.Max(0.001f, spriteDiameter));
    }

    private void LateUpdate()
    {
        if (orb == null) return;
        // A sine wave gives gentle repeated vertical movement without using Rigidbody physics.
        orb.transform.position = center + Vector3.up * (Mathf.Sin(Time.time * bobSpeed) * bobAmplitude);
        if (viewCamera == null) viewCamera = Camera.main;
        if (viewCamera != null) icon.transform.rotation = viewCamera.transform.rotation;
    }

    private void OnDestroy()
    {
        if (orb != null) Destroy(orb);
    }
}
