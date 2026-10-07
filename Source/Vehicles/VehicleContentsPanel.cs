using System;
using System.Collections.Generic;
using JetBrains.Annotations;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Axle.Vehicles;

/// <summary>
/// What is aboard a vehicle, drawn the same way wherever the vehicle is selected - on a map or out on the
/// world map.
/// </summary>
/// <remarks>
/// Each hold gets its own section, in its own unit: heads for the crew bay, kilograms for the cargo bay. The
/// rows are vanilla's contents rows - icon, label, item card, highlight on hover, click to select - because a
/// player already knows them from every container in the game.
/// The one difference between the two places a vehicle can be selected is that goods cannot be put down on the
/// world map, so the abandon buttons are drawn only when asked for. Vanilla's own ITab_ContentsBase cannot be
/// reused for the other half: a world selection is a WorldObject and not a Thing, so there is nothing for it to
/// be a tab of. Drawing both here is what keeps the two panels from drifting apart.
/// </remarks>
[UsedImplicitly]
public static class VehicleContentsPanel {
    private const float TopPadding = 20f;
    private const float RowHeight = 28f;
    private const float RowButtonSize = 24f;
    private const float IconSize = 28f;

    /// <summary>Vanilla's own colours for a contents row, so a row looks like every other contents row.</summary>
    private static readonly Color LabelColor = ITab_Pawn_Gear.ThingLabelColor;

    private static readonly Color HighlightColor = ITab_Pawn_Gear.HighlightColor;

    /// <summary>
    /// Draws the panel into <paramref name="size"/>; <paramref name="allowRemove"/> is what the local map
    /// passes and the world map does not.
    /// </summary>
    public static void Draw(Vector2 size, CompVehicleCargo cargo, bool allowRemove, ref Vector2 scrollPosition,
        ref float lastDrawnHeight) {
        var outRect = new Rect(Vector2.zero, size).ContractedBy(10f);
        outRect.yMin += TopPadding;
        var viewRect = new Rect(0f, 0f, outRect.width - 16f, Mathf.Max(lastDrawnHeight, outRect.height));
        Text.Font = GameFont.Small;
        Widgets.BeginScrollView(outRect, ref scrollPosition, viewRect);
        Widgets.BeginGroup(viewRect);

        var curY = 0f;
        foreach (var bay in cargo.bays) {
            Widgets.ListSeparator(ref curY, viewRect.width,
                "Axle_BaySeparator".Translate(bay.Label.CapitalizeFirst(), bay.Usage));

            // Snapshot: an abandon button mutates the hold while these rows are being drawn.
            var contents = new List<Thing>(bay.Contents);
            if (contents.Count == 0) {
                Widgets.NoneLabel(ref curY, viewRect.width);
                continue;
            }

            foreach (var thing in contents) {
                Action<int>? drop = allowRemove ? count => cargo.Drop(thing, count) : null;
                DrawRow(thing, viewRect.width, ref curY, drop);
            }
        }

        lastDrawnHeight = curY;
        Widgets.EndGroup();
        Widgets.EndScrollView();
    }

    private static void DrawRow(Thing thing, float width, ref float curY, Action<int>? drop) {
        var rect = new Rect(0f, curY, width, RowHeight);
        var buttonY = rect.y + (rect.height - RowButtonSize) / 2f;

        if (drop != null) {
            // Vanilla's two buttons: the count one only makes sense for a stack, and both mean the same thing -
            // take this much back out.
            if (thing.stackCount != 1 && Widgets.ButtonImage(
                    new Rect(rect.x + rect.width - RowButtonSize, buttonY, RowButtonSize, RowButtonSize),
                    CaravanThingsTabUtility.AbandonSpecificCountButtonTex)) {
                Find.WindowStack.Add(new Dialog_Slider("RemoveSliderText".Translate(thing.def.label), 1,
                    thing.stackCount, drop));
            }

            rect.width -= RowButtonSize;
            if (Widgets.ButtonImage(new Rect(rect.x + rect.width - RowButtonSize, buttonY, RowButtonSize,
                    RowButtonSize), CaravanThingsTabUtility.AbandonButtonTex)) {
                drop(thing.stackCount);
            }

            rect.width -= RowButtonSize;
        }

        Widgets.InfoCardButton(rect.width - RowButtonSize, curY, thing);
        rect.width -= RowButtonSize;

        if (Mouse.IsOver(rect)) {
            GUI.color = HighlightColor;
            GUI.DrawTexture(rect, TexUI.HighlightTex);
        }

        if (thing.def.DrawMatSingle?.mainTexture != null) {
            Widgets.ThingIcon(new Rect(4f, curY, IconSize, IconSize), thing);
        }

        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = LabelColor;
        var labelRect = new Rect(36f, curY, rect.width - 36f, rect.height);
        // Vanilla spells a minified thing as the thing inside it, so the row does not read "minified ...".
        var label = (thing.def != ThingDefOf.MinifiedThing
            ? GenLabel.ThingLabel(thing.def, thing.Stuff, thing.stackCount)
            : GenLabel.ThingLabel(thing.GetInnerIfMinified(), thing.stackCount)).CapitalizeFirst();
        Text.WordWrap = false;
        Widgets.Label(labelRect, label.StripTags().Truncate(labelRect.width));
        Text.WordWrap = true;
        Text.Anchor = TextAnchor.UpperLeft;
        TooltipHandler.TipRegion(rect, label);

        if (Widgets.ButtonInvisible(rect)) {
            Find.Selector.Select(thing);
        }

        if (Mouse.IsOver(rect)) {
            TargetHighlighter.Highlight(thing);
        }

        curY += RowHeight;
    }
}
