/*
Thrum
Copyright (C) 2026  Thrum contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using DS4Windows;
using DS4WinWPF.DS4Control.DTOXml;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using System.Xml.Serialization;

namespace DS4WindowsTests;

/// <summary>
/// Walks every per-slot setting of the store by reflection, so a setting added
/// later is checked without touching this file: it must survive a save and a
/// load, ResetProfile must clear it, and a file without it must load the same
/// value a reset gives.
/// </summary>
[TestClass]
public class ProfilePersistenceTests
{
    private const BindingFlags AllInstance =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>
    /// Per-slot state that is not part of a profile file: which profile the
    /// slot uses, app settings stored per slot, and values worked out from
    /// other settings.
    /// </summary>
    private static readonly string[] NotInTheProfile =
    {
        "profilePath", "olderProfilePath", "distanceProfiles",
        "loadedProfile", "unreadProfile",
        "profileActionCount", "containsCustomAction", "containsCustomExtras",
        "lightbarSettingInfo.ds4winSettings.useCustomLed",
        "lightbarSettingInfo.ds4winSettings.m_CustomLed",
    };

    /// <summary>
    /// Settings a single changed field cannot round trip, each for a reason of
    /// its own. Everything else must.
    /// </summary>
    private static readonly string[] NotSavedAlone =
    {
        // Runtime copies of the button sensitivity.
        "buttonMouseInfos.activeButtonSensitivity",
        "buttonMouseInfos.tempButtonSensitivity",
        // No control in the editor and no element in the file.
        "lsOutputSettings.outputSettings.flickSettings.minCutoff",
        "lsOutputSettings.outputSettings.flickSettings.beta",
        "rsOutputSettings.outputSettings.flickSettings.minCutoff",
        "rsOutputSettings.outputSettings.flickSettings.beta",
        "outputVirtualTriggerButtons",
        // Read from old files only, as GameBarControllerCompatibility.
        "gameBarHomeButtonSupport", "gameBarProfileName",
        // Kept consistent with the rest of their group on load; AudioHaptics
        // and TriggerLab have tests of their own.
        "audioHapticsSettings.<StreamAppAudioToController>k__BackingField",
        "audioHapticsSettings.<StreamAppAudioToHeadsetOnly>k__BackingField",
        "triggerLabSettings",
    };

    /// <summary>
    /// Settings with a range or a step: a value the editor can really set.
    /// </summary>
    private static readonly Dictionary<string, object> ValidValues = new()
    {
        ["lsOutputSettings.outputSettings.controlSettings.deltaAccelSettings.minfactor"] = 1.5,
        ["rsOutputSettings.outputSettings.controlSettings.deltaAccelSettings.minfactor"] = 1.5,
        ["gyroMouseInfo.minThreshold"] = 2.5,
        ["touchpadRelMouse.minThreshold"] = 2.5,
        ["touchMStickInfo.rotationRad"] = 30.0 * Math.PI / 180.0,
        ["outputDevType"] = OutContType.ViiperDS4,
        ["previousOutputDevType"] = OutContType.ViiperDS4,
    };

    /// <summary>
    /// The working values of a custom curve. The saved text is
    /// CustomDefinition; the rest is rebuilt from it when the curve is used.
    /// </summary>
    private static bool IsCurveInternal(string path) =>
        path.Contains("OutBezierCurveObj") && !path.Contains("CustomDefinition");

    private static bool IsListed(string[] list, string path) =>
        list.Any(item => path == item ||
            path.StartsWith(item + ".", StringComparison.Ordinal));

    private static bool IsExempt(string path) =>
        IsCurveInternal(path) || IsListed(NotInTheProfile, path);

    [TestMethod]
    public void EveryProfileSettingSurvivesASaveAndALoad()
    {
        List<string> paths = Snapshot(new BackingStore(), 0).Keys.ToList();
        Assert.IsTrue(paths.Count > 300, $"Only {paths.Count} settings were found.");

        List<string> lost = new List<string>();
        foreach (string target in paths.Where(path => !IsExempt(path) &&
            !IsListed(NotSavedAlone, path)))
        {
            BackingStore source = new BackingStore();
            object before = null;
            object changed = null;
            Visit(source, 0, (path, get, set, type) =>
            {
                if (path == target)
                {
                    before = get();
                    changed = ValidValues.TryGetValue(path, out object valid) ?
                        valid : Change(before, type);
                    set(changed);
                }
            });

            Assert.IsFalse(Same(before, changed), $"{target} was not changed.");

            BackingStore loaded = new BackingStore();
            Load(loaded, 0, Save(source, 0));
            object after = Snapshot(loaded, 0)[target];
            if (!Same(after, changed))
            {
                lost.Add($"{target}: saved {changed}, loaded {after ?? "null"}");
            }
        }

        Assert.AreEqual(0, lost.Count, Environment.NewLine +
            string.Join(Environment.NewLine, lost));
    }

    [TestMethod]
    public void ResetProfileClearsEverySetting()
    {
        BackingStore used = new BackingStore();
        Visit(used, 0, (path, get, set, type) => set(Change(get(), type)));
        used.ResetProfile(0);

        BackingStore clean = new BackingStore();
        clean.ResetProfile(0);

        AssertSame(Snapshot(clean, 0), Snapshot(used, 0), "left over");
    }

    [TestMethod]
    public void MissingElementsLoadTheDefaultsAResetGives()
    {
        for (int slot = 0; slot < Global.TEST_PROFILE_ITEM_COUNT; slot++)
        {
            BackingStore clean = new BackingStore();
            clean.ResetProfile(slot);

            BackingStore loaded = new BackingStore();
            loaded.ResetProfile(slot);
            Load(loaded, slot, "<DS4Windows></DS4Windows>");

            AssertSame(Snapshot(clean, slot), Snapshot(loaded, slot),
                $"slot {slot} loads");
        }
    }

    private static void AssertSame(Dictionary<string, object> expected,
        Dictionary<string, object> actual, string verb)
    {
        List<string> wrong = expected.Keys
            .Where(path => !IsExempt(path) && !Same(expected[path], actual[path]))
            .Select(path => $"{path}: should be {expected[path] ?? "null"}, {verb} {actual[path] ?? "null"}")
            .ToList();
        Assert.AreEqual(0, wrong.Count, Environment.NewLine +
            string.Join(Environment.NewLine, wrong));
    }

    internal static string Save(BackingStore store, int slot)
    {
        StringWriter text = new StringWriter();
        using (XmlWriter writer = XmlWriter.Create(text, new XmlWriterSettings { Indent = true }))
        {
            ProfileDTO dto = new ProfileDTO { DeviceIndex = slot };
            dto.MapFrom(store);
            ProfileDTO.SharedSerializer.Serialize(writer, dto,
                new XmlSerializerNamespaces(new[] { XmlQualifiedName.Empty }));
        }

        return text.ToString();
    }

    internal static void Load(BackingStore store, int slot, string xml)
    {
        ProfileDTO dto = (ProfileDTO)ProfileDTO.SharedSerializer.Deserialize(new StringReader(xml));
        dto.DeviceIndex = slot;
        dto.MapTo(store);
    }

    internal static Dictionary<string, object> Snapshot(BackingStore store, int slot)
    {
        Dictionary<string, object> values = new Dictionary<string, object>();
        Visit(store, slot, (path, get, set, type) => values[path] = get());
        return values;
    }

    private static bool Same(object first, object second) =>
        first is double x && second is double y ?
            Math.Abs(x - y) < 1e-6 : Equals(first, second);

    private static bool IsLeaf(Type type) =>
        type.IsPrimitive || type.IsEnum || type == typeof(string);

    /// <summary>Another valid value of the same type.</summary>
    private static object Change(object value, Type type)
    {
        if (type == typeof(bool)) return !(bool)value;
        if (type == typeof(string)) return "9";
        if (type == typeof(byte)) return (byte)((byte)value == 2 ? 1 : 2);
        if (type == typeof(sbyte)) return (sbyte)3;
        if (type == typeof(int)) return (int)value == 1 ? 2 : 1;
        if (type == typeof(uint)) return (uint)value == 1 ? 2u : 1u;
        if (type == typeof(double)) return Math.Abs((double)value - 0.5) < 0.01 ? 0.7 : 0.5;
        if (type == typeof(float)) return 0.5f;
        if (type.IsEnum)
        {
            foreach (object other in Enum.GetValues(type))
            {
                if (!other.Equals(value) && Convert.ToInt64(other) != 0) return other;
            }
        }

        return value;
    }

    private delegate void Visitor(string path, Func<object> get, Action<object> set, Type type);

    private static void Visit(BackingStore store, int slot, Visitor visitor)
    {
        foreach (FieldInfo field in typeof(BackingStore).GetFields(AllInstance))
        {
            if (!field.FieldType.IsArray) continue;

            Array items = (Array)field.GetValue(store);
            if (items == null || items.Length != Global.TEST_PROFILE_ITEM_COUNT) continue;

            Type type = field.FieldType.GetElementType();
            if (IsLeaf(type))
            {
                visitor(field.Name, () => items.GetValue(slot),
                    value => items.SetValue(value, slot), type);
            }
            else if (!typeof(IEnumerable).IsAssignableFrom(type) &&
                type != typeof(ControlSettingsGroup))
            {
                VisitObject(items.GetValue(slot), type, field.Name, 0, visitor);
            }
        }
    }

    private static void VisitObject(object item, Type type, string path, int depth,
        Visitor visitor)
    {
        if (item == null || depth > 6) return;

        for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
        {
            foreach (FieldInfo field in current.GetFields(AllInstance | BindingFlags.DeclaredOnly))
            {
                if (typeof(Delegate).IsAssignableFrom(field.FieldType)) continue;

                string name = path + "." + field.Name;
                if (IsLeaf(field.FieldType))
                {
                    visitor(name, () => field.GetValue(item),
                        value => field.SetValue(item, value), field.FieldType);
                }
                else if (field.FieldType.IsValueType && !field.IsInitOnly)
                {
                    foreach (FieldInfo part in field.FieldType.GetFields(AllInstance))
                    {
                        if (!IsLeaf(part.FieldType)) continue;

                        visitor(name + "." + part.Name,
                            () => part.GetValue(field.GetValue(item)),
                            value =>
                            {
                                object box = field.GetValue(item);
                                part.SetValue(box, value);
                                field.SetValue(item, box);
                            }, part.FieldType);
                    }
                }
                else if (!typeof(IEnumerable).IsAssignableFrom(field.FieldType) &&
                    field.FieldType.Namespace?.StartsWith("DS4", StringComparison.Ordinal) == true)
                {
                    VisitObject(field.GetValue(item), field.FieldType, name, depth + 1, visitor);
                }
            }
        }
    }
}
