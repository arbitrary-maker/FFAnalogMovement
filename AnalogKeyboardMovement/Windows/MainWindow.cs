using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using AnalogKeyboardMovement.Movement;
using FFXIVClientStructs.FFXIV.Client.System.Input;

namespace AnalogKeyboardMovement.Windows;

public class MainWindow : Window
{
    private const float MinimumThresholdGap = 0.01f;

    private static readonly Vector4 IdleColor = new(0.55f, 0.55f, 0.55f, 1f);
    private static readonly Vector4 WalkColor = new(0.35f, 0.75f, 1f, 1f);
    private static readonly Vector4 RunColor = new(1f, 0.6f, 0.25f, 1f);
    private static readonly Vector4 KeyColor = new(1f, 1f, 1f, 0.55f);
    private static readonly Vector4 SentColor = new(0.45f, 0.9f, 0.45f, 1f);
    private static readonly Vector4 OppositeColor = new(0.75f, 0.5f, 1f, 1f);
    private static readonly Vector4 TrackColor = new(0.12f, 0.12f, 0.12f, 1f);

    private readonly Plugin plugin;
    private string sdkLibraryPath;
    private int draggedHandle = -1;
    private bool draggingOppositeRange;
    private readonly List<KeyReading> keyReadings = new();

    public MainWindow(Plugin plugin)
        : base("Analog Keyboard Movement")
    {
        this.plugin = plugin;
        sdkLibraryPath = plugin.Configuration.WootingSdkLibraryPath;
        Size = new Vector2(520, 720);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var gamepad = plugin.GameGamepadEnabled;
        if (gamepad.HasValue)
        {
            var gamepadEnabled = gamepad.Value;
            if (ImGui.Checkbox("Game gamepad input", ref gamepadEnabled))
                plugin.GameGamepadEnabled = gamepadEnabled;
            ImGui.SameLine();
            if (gamepadEnabled)
                ImGui.TextDisabled("FFXIV setting, needed for diagonals.");
            else
                ImGui.TextColored(RunColor, "Off: diagonal movement will not work.");
        }

        ImGui.TextWrapped($"Status: {plugin.Movement.Status}");

        var snapshot = plugin.Movement.Snapshot;
        plugin.Movement.CopyKeyReadings(keyReadings);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Text("Walk and run");
        ImGui.TextDisabled("Drag the handles. Your own Run/Walk toggle comes back when you let go.");
        DrawThresholdSlider(snapshot.KeyMagnitude);

        ImGui.Spacing();
        ImGui.Text("Pair range");
        DrawOppositeRangeSetting();

        ImGui.Spacing();
        DrawVectorPlot(snapshot);

        ImGui.Spacing();
        if (!ImGui.CollapsingHeader("Advanced"))
            return;

        ImGui.Text("Movement keys");
        DrawKeyBars();


        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Text("Wooting Analog SDK");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##sdkPath", ref sdkLibraryPath, 512);
        if (ImGui.Button("Apply SDK DLL path"))
            plugin.SetWootingSdkLibraryPath(sdkLibraryPath);
        ImGui.TextDisabled("Bundled by default. Relative paths start beside the plugin.");
    }

    // One bar from 0 to 1 key travel with two handles: walk start and run start.
    private void DrawThresholdSlider(float keyMagnitude)
    {
        var configuration = plugin.Configuration;
        var drawList = ImGui.GetWindowDrawList();
        var handleRadius = 7f;
        var width = MathF.Max(ImGui.GetContentRegionAvail().X - (handleRadius * 2f), 50f);
        var height = 22f;
        var origin = ImGui.GetCursorScreenPos();
        var barLeft = origin.X + handleRadius;
        var barTop = origin.Y + (height / 2f) - 4f;
        var barBottom = barTop + 8f;
        var centerY = origin.Y + (height / 2f);

        ImGui.InvisibleButton("##thresholds", new Vector2(width + (handleRadius * 2f), height));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        float ToX(float value) => barLeft + (Math.Clamp(value, 0f, 1f) * width);
        float FromX(float x) => Math.Clamp((x - barLeft) / width, 0f, 1f);

        var walk = configuration.WalkThreshold;
        var run = configuration.RunThreshold;

        if (ImGui.IsItemActivated())
        {
            var mouseValue = FromX(ImGui.GetIO().MousePos.X);
            draggedHandle = MathF.Abs(mouseValue - walk) <= MathF.Abs(mouseValue - run) ? 0 : 1;
            if (MathF.Abs(walk - run) < 0.001f)
                draggedHandle = mouseValue < walk ? 0 : 1;
        }

        if (active && draggedHandle >= 0)
        {
            var mouseValue = MathF.Round(FromX(ImGui.GetIO().MousePos.X), 2);
            if (draggedHandle == 0)
                configuration.WalkThreshold = walk = Math.Clamp(mouseValue, MinimumThresholdGap, run - MinimumThresholdGap);
            else
                configuration.RunThreshold = run = Math.Clamp(mouseValue, walk + MinimumThresholdGap, 1f);
        }

        if (ImGui.IsItemDeactivated())
        {
            draggedHandle = -1;
            configuration.Save();
        }

        // Behind the track, per axis: the depths at which the opposite key would pair with that
        // axis's deepest key. Pairing decides whether both keys are sent, so it shapes when
        // moving is allowed or blocked.
        var pairRange = Math.Clamp(configuration.OppositeKeysRange, 0f, 1f);
        foreach (var (sideA, sideB) in new[] { (Side.Forward, Side.Back), (Side.Left, Side.Right) })
        {
            var deepest = MathF.Max(SideDepth(sideA), SideDepth(sideB));
            if (deepest <= 0f)
                continue;

            var bandStart = MathF.Max(deepest >= walk ? 0f : walk, deepest - pairRange);
            var bandEnd = MathF.Min(1f, deepest + pairRange);
            if (bandEnd > bandStart)
            {
                drawList.AddRectFilled(
                    new Vector2(ToX(bandStart), origin.Y + 2f),
                    new Vector2(ToX(bandEnd), origin.Y + height - 2f),
                    ImGui.GetColorU32(OppositeColor with { W = 0.3f }), 3f);
            }
        }

        drawList.AddRectFilled(new Vector2(ToX(0f), barTop), new Vector2(ToX(walk), barBottom), ImGui.GetColorU32(IdleColor with { W = 0.45f }), 3f);
        drawList.AddRectFilled(new Vector2(ToX(walk), barTop), new Vector2(ToX(run), barBottom), ImGui.GetColorU32(WalkColor with { W = 0.6f }));
        drawList.AddRectFilled(new Vector2(ToX(run), barTop), new Vector2(ToX(1f), barBottom), ImGui.GetColorU32(RunColor with { W = 0.6f }), 3f);

        // Live travel of every contributing movement key, each a marker in its own zone colour.
        // A key shared by several bindings is drawn once.
        Span<int> drawnKeys = stackalloc int[keyReadings.Count];
        var drawnCount = 0;
        foreach (var reading in keyReadings)
        {
            if (!reading.ModifiersMatch || reading.Unmapped || reading.Depth <= 0f
                || drawnKeys[..drawnCount].Contains((int)reading.Key))
                continue;

            drawnKeys[drawnCount++] = (int)reading.Key;
            var x = ToX(reading.Depth);
            var color = ImGui.GetColorU32(DepthColor(reading.Depth, true));
            drawList.AddLine(new Vector2(x, origin.Y), new Vector2(x, origin.Y + height), color, 2f);
            drawList.AddTriangleFilled(new Vector2(x - 4f, origin.Y), new Vector2(x + 4f, origin.Y), new Vector2(x, origin.Y + 5f), color);
        }

        var outline = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.8f));
        var walkHot = (hovered || active) && draggedHandle is -1 or 0;
        var runHot = (hovered || active) && draggedHandle is -1 or 1;
        drawList.AddCircleFilled(new Vector2(ToX(walk), centerY), walkHot ? handleRadius + 1f : handleRadius, ImGui.GetColorU32(WalkColor));
        drawList.AddCircle(new Vector2(ToX(walk), centerY), handleRadius, outline);
        drawList.AddCircleFilled(new Vector2(ToX(run), centerY), runHot ? handleRadius + 1f : handleRadius, ImGui.GetColorU32(RunColor));
        drawList.AddCircle(new Vector2(ToX(run), centerY), handleRadius, outline);

        ImGui.TextColored(WalkColor, $"Walk from {walk * 100f:0}% travel");
        ImGui.SameLine();
        ImGui.TextColored(RunColor, $"   Run from {run * 100f:0}% travel");
        ImGui.SameLine();
        ImGui.TextColored(KeyColor, $"   Speed from {keyMagnitude * 100f:0}%");
        ImGui.SameLine();
        ImGui.TextColored(OppositeColor, $"   Pair ±{pairRange * 100f:0}%");
    }

    private Vector4 DepthColor(float depth, bool modifiersMatch)
    {
        var configuration = plugin.Configuration;
        if (!modifiersMatch)
            return IdleColor with { W = 0.35f };
        if (depth >= configuration.RunThreshold)
            return RunColor;
        return depth >= configuration.WalkThreshold ? WalkColor : KeyColor;
    }

    // Single-handle slider in the same style as the walk/run slider. The filled part is the
    // opposite-keys range itself.
    private void DrawOppositeRangeSetting()
    {
        var configuration = plugin.Configuration;
        ImGui.TextDisabled("Opposite keys this close in depth are paired: both keys are pressed. One must be past walk.");

        var drawList = ImGui.GetWindowDrawList();
        var handleRadius = 7f;
        var width = MathF.Max(ImGui.GetContentRegionAvail().X - (handleRadius * 2f), 50f);
        var height = 22f;
        var origin = ImGui.GetCursorScreenPos();
        var barLeft = origin.X + handleRadius;
        var barTop = origin.Y + (height / 2f) - 4f;
        var barBottom = barTop + 8f;
        var centerY = origin.Y + (height / 2f);

        ImGui.InvisibleButton("##oppositeRange", new Vector2(width + (handleRadius * 2f), height));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        float ToX(float value) => barLeft + (Math.Clamp(value, 0f, 1f) * width);

        if (ImGui.IsItemActivated())
            draggingOppositeRange = true;
        if (active && draggingOppositeRange)
            configuration.OppositeKeysRange = MathF.Round(Math.Clamp((ImGui.GetIO().MousePos.X - barLeft) / width, 0f, 1f), 2);
        if (ImGui.IsItemDeactivated())
        {
            draggingOppositeRange = false;
            configuration.Save();
        }

        var range = Math.Clamp(configuration.OppositeKeysRange, 0f, 1f);
        drawList.AddRectFilled(new Vector2(ToX(0f), barTop), new Vector2(ToX(1f), barBottom), ImGui.GetColorU32(TrackColor), 3f);
        drawList.AddRectFilled(new Vector2(ToX(0f), barTop), new Vector2(ToX(range), barBottom), ImGui.GetColorU32(OppositeColor with { W = 0.6f }), 3f);
        drawList.AddCircleFilled(new Vector2(ToX(range), centerY), hovered || active ? handleRadius + 1f : handleRadius, ImGui.GetColorU32(OppositeColor));
        drawList.AddCircle(new Vector2(ToX(range), centerY), handleRadius, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.8f)));

        ImGui.TextColored(OppositeColor, $"Paired within {range * 100f:0}%");
    }

    // Polar plot of what matters for movement: the key direction, and the normalized magnitude
    // (the deepest movement key's travel) against the walk and run rings.
    private void DrawVectorPlot(MovementSnapshot snapshot)
    {
        var configuration = plugin.Configuration;
        var drawList = ImGui.GetWindowDrawList();
        var size = MathF.Min(ImGui.GetContentRegionAvail().X, 240f);
        var origin = ImGui.GetCursorScreenPos();
        var center = origin + new Vector2(size / 2f, size / 2f);
        var radius = (size / 2f) - 6f;
        const int segments = 64;

        Vector2 ToScreen(float x, float y) => center + new Vector2(x * radius, -y * radius);

        drawList.AddCircleFilled(center, radius, ImGui.GetColorU32(RunColor with { W = 0.16f }), segments);
        drawList.AddCircleFilled(center, configuration.RunThreshold * radius, ImGui.GetColorU32(WalkColor with { W = 0.18f }), segments);
        drawList.AddCircleFilled(center, configuration.WalkThreshold * radius, ImGui.GetColorU32(new Vector4(0.12f, 0.12f, 0.12f, 1f)), segments);
        drawList.AddCircle(center, radius, ImGui.GetColorU32(IdleColor), segments, 1.5f);
        drawList.AddCircle(center, configuration.RunThreshold * radius, ImGui.GetColorU32(RunColor), segments, 1.5f);
        drawList.AddCircle(center, configuration.WalkThreshold * radius, ImGui.GetColorU32(WalkColor), segments, 1.5f);

        var axisColor = ImGui.GetColorU32(IdleColor with { W = 0.35f });
        drawList.AddLine(ToScreen(-1f, 0f), ToScreen(1f, 0f), axisColor);
        drawList.AddLine(ToScreen(0f, -1f), ToScreen(0f, 1f), axisColor);

        var keyLength = MathF.Sqrt((snapshot.KeyX * snapshot.KeyX) + (snapshot.KeyY * snapshot.KeyY));
        var angle = 0f;
        if (keyLength > 0f)
        {
            var directionX = snapshot.KeyX / keyLength;
            var directionY = snapshot.KeyY / keyLength;
            angle = MathF.Atan2(directionX, directionY) * (180f / MathF.PI);
            var magnitude = Math.Clamp(snapshot.KeyMagnitude, 0f, 1f);
            var stageColor = snapshot.Stage switch
            {
                MovementStage.Run => RunColor,
                MovementStage.Walk => WalkColor,
                _ => KeyColor,
            };
            DrawArrow(drawList, center, ToScreen(directionX * magnitude, directionY * magnitude), ImGui.GetColorU32(stageColor), 3f);
        }

        ImGui.Dummy(new Vector2(size, size));
        ImGui.SameLine();
        ImGui.BeginGroup();
        ImGui.TextColored(KeyColor, "Arrow: direction and depth");
        ImGui.TextColored(WalkColor, "Inner ring: walk");
        ImGui.TextColored(RunColor, "Middle ring: run");
        ImGui.Spacing();
        ImGui.Text($"Direction: {angle:0}°");
        ImGui.Text($"Magnitude: {snapshot.KeyMagnitude * 100f:0}%");
        ImGui.Text($"State: {snapshot.Stage}");
        ImGui.TextWrapped($"Output: {DescribeOutput(snapshot.Output)}");
        ImGui.EndGroup();
    }

    private static string DescribeOutput(MovementOutput output) => output switch
    {
        MovementOutput.Keys => "keys",
        MovementOutput.OppositeKeys => "keys, paired",
        MovementOutput.Stick => "analog stick",
        _ => "none",
    };

    private static string BindingName(InputId binding) => binding switch
    {
        InputId.MOVE_FORE => "Forward",
        InputId.MOVE_BACK => "Back",
        InputId.MOVE_LEFT => "Left / Turn",
        InputId.MOVE_RIGHT => "Right / Turn",
        InputId.MOVE_STRIFE_L => "Strafe left",
        InputId.MOVE_STRIFE_R => "Strafe right",
        _ => binding.ToString(),
    };

    private static string KeyName(KeyReading reading)
    {
        var name = reading.Key.ToString();
        if ((reading.Modifiers & KeyModifierFlag.Alt) != 0)
            name = "Alt+" + name;
        if ((reading.Modifiers & KeyModifierFlag.Shift) != 0)
            name = "Shift+" + name;
        if ((reading.Modifiers & KeyModifierFlag.Ctrl) != 0)
            name = "Ctrl+" + name;
        return name;
    }

    private enum Side
    {
        Forward,
        Back,
        Left,
        Right,
    }

    private static Side SideOf(InputId binding) => binding switch
    {
        InputId.MOVE_FORE => Side.Forward,
        InputId.MOVE_BACK => Side.Back,
        InputId.MOVE_LEFT or InputId.MOVE_STRIFE_L => Side.Left,
        _ => Side.Right,
    };

    private static Side Opposite(Side side) => side switch
    {
        Side.Forward => Side.Back,
        Side.Back => Side.Forward,
        Side.Left => Side.Right,
        _ => Side.Left,
    };

    private float SideDepth(Side side)
    {
        var maximum = 0f;
        foreach (var reading in keyReadings)
        {
            if (reading.ModifiersMatch && !reading.Unmapped && SideOf(reading.Binding) == side)
                maximum = MathF.Max(maximum, reading.Depth);
        }

        return maximum;
    }

    // One bar per bound movement key, grouped by axis: its live analog depth against the walk and
    // run thresholds, the opposite-keys band, and whether the plugin is pressing it in the game.
    private void DrawKeyBars()
    {
        if (keyReadings.Count == 0)
        {
            ImGui.TextDisabled("Enable analog movement and focus the game.");
            return;
        }

        ImGui.TextDisabled("Forward / Back");
        DrawKeyBarGroup(Side.Forward, Side.Back);
        ImGui.Spacing();
        ImGui.TextDisabled("Left / Right (turn and strafe)");
        DrawKeyBarGroup(Side.Left, Side.Right);

        ImGui.TextDisabled("sent: pressed in the game. paired: both opposite keys sent. not this bind: the held modifiers point this key at another binding.");
    }

    private void DrawKeyBarGroup(Side first, Side second)
    {
        var configuration = plugin.Configuration;
        var drawList = ImGui.GetWindowDrawList();
        var labelWidth = 170f;
        var stateWidth = 90f;
        var barHeight = ImGui.GetTextLineHeight();
        var walk = configuration.WalkThreshold;
        var range = Math.Clamp(configuration.OppositeKeysRange, 0f, 1f);
        var firstDepth = SideDepth(first);
        var secondDepth = SideDepth(second);
        var paired = firstDepth > 0f && secondDepth > 0f
            && MathF.Max(firstDepth, secondDepth) >= walk
            && MathF.Abs(firstDepth - secondDepth) <= range;

        foreach (var reading in keyReadings)
        {
            var side = SideOf(reading.Binding);
            if (side != first && side != second)
                continue;

            var active = reading.Depth > 0f && reading.ModifiersMatch;
            var label = $"{BindingName(reading.Binding)}  {KeyName(reading)}";
            if (active)
                ImGui.Text(label);
            else
                ImGui.TextDisabled(label);

            ImGui.SameLine(labelWidth);
            var origin = ImGui.GetCursorScreenPos();
            var width = MathF.Max(ImGui.GetContentRegionAvail().X - stateWidth, 40f);
            var end = origin + new Vector2(width, barHeight);
            drawList.AddRectFilled(origin, end, ImGui.GetColorU32(TrackColor), 2f);

            // Behind the value: the depths at which this key would pair with its opposite key. One
            // of the two must be past walk, so with a light partner this key must reach walk.
            var oppositeDepth = side == first ? secondDepth : firstDepth;
            if (reading.ModifiersMatch && oppositeDepth > 0f)
            {
                var bandStart = MathF.Max(oppositeDepth >= walk ? 0f : walk, oppositeDepth - range);
                var bandEnd = MathF.Min(1f, oppositeDepth + range);
                if (bandEnd > bandStart)
                {
                    drawList.AddRectFilled(
                        new Vector2(origin.X + (width * bandStart), origin.Y),
                        new Vector2(origin.X + (width * bandEnd), end.Y),
                        ImGui.GetColorU32(OppositeColor with { W = 0.35f }), 2f);
                }
            }

            // The value itself, drawn slimmer so the band stays visible around it.
            var depth = Math.Clamp(reading.Depth, 0f, 1f);
            var inset = barHeight * 0.25f;
            if (depth > 0f)
            {
                drawList.AddRectFilled(
                    new Vector2(origin.X, origin.Y + inset),
                    new Vector2(origin.X + (width * depth), end.Y - inset),
                    ImGui.GetColorU32(DepthColor(depth, reading.ModifiersMatch)), 2f);
            }

            var walkX = origin.X + (width * walk);
            var runX = origin.X + (width * configuration.RunThreshold);
            drawList.AddLine(new Vector2(walkX, origin.Y), new Vector2(walkX, end.Y), ImGui.GetColorU32(WalkColor), 1.5f);
            drawList.AddLine(new Vector2(runX, origin.Y), new Vector2(runX, end.Y), ImGui.GetColorU32(RunColor), 1.5f);
            ImGui.Dummy(new Vector2(width, barHeight));

            ImGui.SameLine();
            if (reading.Unmapped)
                ImGui.TextColored(RunColor, "no mapping");
            else if (!reading.ModifiersMatch)
                ImGui.TextDisabled("not this bind");
            else if (reading.SentToGame && paired)
                ImGui.TextColored(OppositeColor, $"{depth * 100f,3:0}% paired");
            else if (reading.SentToGame)
                ImGui.TextColored(SentColor, $"{depth * 100f,3:0}% sent");
            else
                ImGui.TextDisabled($"{depth * 100f,3:0}%");
        }
    }

    private static void DrawArrow(ImDrawListPtr drawList, Vector2 from, Vector2 to, uint color, float thickness)
    {
        var delta = to - from;
        var length = delta.Length();
        if (length < 1f)
            return;

        var direction = delta / length;
        var normal = new Vector2(-direction.Y, direction.X);
        var headLength = MathF.Min(12f, length * 0.5f);
        var headBase = to - (direction * headLength);
        drawList.AddLine(from, headBase, color, thickness);
        drawList.AddTriangleFilled(to, headBase + (normal * headLength * 0.5f), headBase - (normal * headLength * 0.5f), color);
    }
}
