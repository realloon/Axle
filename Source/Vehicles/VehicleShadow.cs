using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// The shadow a vehicle casts on the ground: its own footprint as a long rounded rectangle.
/// </summary>
/// <remarks>
/// Vanilla's shadow is a ShadowData volume stretched over a fixed soft texture and drawn into the map mesh, so it
/// is a plain panel and no use to something the dynamic drawer draws every frame. Hence a mask generated per
/// footprint, drawn with ShaderDatabase.Transparent because vanilla's shadow shader does not sample a texture.
/// The mask carries the body's proportions and the quad is scaled evenly, which is what keeps the soft edge one
/// width all the way round: stretching a square mask over a long body would thin the long sides and bow the
/// corners. The lean comes from GenCelestial.LightType.Shadow, the same light the map's wall shadows use.
/// </remarks>
[StaticConstructorOnStartup]
[UsedImplicitly]
public static class VehicleShadow {
    /// <summary>Texels across a mask. One mask per footprint, so this is spent once.</summary>
    private const int MaskSize = 128;

    /// <summary>How much of the body the shadow covers.</summary>
    private const float Coverage = 0.9f;

    /// <summary>Width of the soft edge, in cells, the same on every side.</summary>
    private const float Feather = 0.35f;

    /// <summary>How tall the vehicle casts as, against the light vector's cells per wall of height.</summary>
    private const float Height = 0.2f;

    /// <summary>
    /// How far the lean may push the shadow off the body, in cells. A wall's shadow is meant to stretch right
    /// out when the sun is low; a vehicle's is not, or it reads as the vehicle floating.
    /// </summary>
    private const float MaxLean = 0.3f;

    /// <summary>
    /// How far the shadow sits below the body, in cells. The sprite is drawn from a slightly raised angle, so
    /// where it meets the ground is lower than the middle of the sprite - vanilla's ShadowData.offset, in effect.
    /// </summary>
    private const float GroundDrop = 0.15f;

    /// <summary>
    /// Darkness at full daylight, before GenCelestial fades it out. Not the sky's own shadow colour: vanilla
    /// fades that towards white, which tells an alpha-blended material nothing, so its fade scalar is used.
    /// </summary>
    private const float Strength = 0.3f;

    private static readonly Dictionary<(int Width, int Length), (Texture2D Mask, Material Material)> Masks = [];

    public static void Draw(Vector3 root, float heading, IntVec2 footprint) {
        var map = Find.CurrentMap;
        if (map == null || map.Biome.disableShadows || !DebugViewSettings.drawShadows) {
            return;
        }

        var cell = root.ToIntVec3();
        if (cell.InBounds(map) && cell.Roofed(map)) {
            return;
        }

        var (_, material) = MaskFor(footprint.x, footprint.z);
        material.color = new Color(0f, 0f, 0f, Strength * GenCelestial.CurShadowStrength(map));

        var light = GenCelestial.GetLightSourceInfo(map, GenCelestial.LightType.Shadow).vector;
        var lean = Vector3.ClampMagnitude(new Vector3(light.x, 0f, light.y) * Height, MaxLean);
        var pos = root + lean + new Vector3(0f, 0f, -GroundDrop);
        pos.y = AltitudeLayer.Shadows.AltitudeFor();

        var extent = Mathf.Max(footprint.x, footprint.z) * Coverage;
        var matrix = Matrix4x4.TRS(pos, Quaternion.Euler(0f, heading, 0f), new Vector3(extent, 1f, extent));
        Graphics.DrawMesh(MeshPool.plane10, matrix, material, 0);
    }

    private static (Texture2D Mask, Material Material) MaskFor(int width, int length) {
        if (Masks.TryGetValue((width, length), out var cached)) {
            return cached;
        }

        var mask = MakeMask(width, length);
        var entry = (mask, MaterialPool.MatFrom(mask, ShaderDatabase.Transparent, Color.white));
        Masks[(width, length)] = entry;
        return entry;
    }

    /// <summary>
    /// A body's shadow seen from above: a long rounded rectangle, black, with a soft edge.
    /// </summary>
    /// <remarks>
    /// The outline is a superellipse - fourth powers, round corners without round sides. The ramp is the distance
    /// to that outline rather than the outline's own value, which is what makes the edge one width in cells.
    /// </remarks>
    private static Texture2D MakeMask(int width, int length) {
        var span = Mathf.Max(width, length) * Coverage;
        var halfWidth = width * Coverage / 2f;
        var halfLength = length * Coverage / 2f;
        var pixels = new Color32[MaskSize * MaskSize];

        for (var y = 0; y < MaskSize; y++) {
            for (var x = 0; x < MaskSize; x++) {
                var u = Mathf.Abs((((x + 0.5f) / MaskSize * 2f - 1f) * span / 2f) / halfWidth);
                var v = Mathf.Abs((((y + 0.5f) / MaskSize * 2f - 1f) * span / 2f) / halfLength);

                // r is 1 on the outline; (1 - r) / |grad r| is the distance inside it, in cells.
                var quad = u * u * u * u + v * v * v * v;
                var r = Mathf.Pow(quad, 0.25f);
                var gradient = Mathf.Pow(quad, -0.75f)
                               * Mathf.Sqrt(u * u * u * u * u * u / (halfWidth * halfWidth)
                                            + v * v * v * v * v * v / (halfLength * halfLength));
                var alpha = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((1f - r) / Mathf.Max(gradient, 1e-6f) / Feather));
                pixels[y * MaskSize + x] = new Color32(0, 0, 0, (byte)(alpha * 255f));
            }
        }

        var texture = new Texture2D(MaskSize, MaskSize, TextureFormat.RGBA32, mipChain: true) {
            wrapMode = TextureWrapMode.Clamp,
        };
        texture.SetPixels32(pixels);
        texture.Apply();
        return texture;
    }
}
