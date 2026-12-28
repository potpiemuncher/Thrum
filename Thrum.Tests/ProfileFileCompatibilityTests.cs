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
using DS4WinWPF.DS4Control;
using DS4WinWPF.DS4Control.DTOXml;
using DS4WinWPF.DS4Forms.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Serialization;

namespace DS4WindowsTests;

/// <summary>
/// Settings files written by earlier versions, and the values that used to be
/// lost or changed between a save and a load.
/// </summary>
[TestClass]
public class ProfileFileCompatibilityTests
{
    private CultureInfo previousCulture;

    [TestInitialize]
    public void RememberCulture() => previousCulture = CultureInfo.CurrentCulture;

    [TestCleanup]
    public void RestoreCulture() => CultureInfo.CurrentCulture = previousCulture;

    private static BackingStore LoadProfile(string xml)
    {
        BackingStore store = new BackingStore();
        store.ResetProfile(0);
        ProfilePersistenceTests.Load(store, 0, xml);
        return store;
    }

    private static BackingStore SaveAndLoad(BackingStore store) =>
        LoadProfile(ProfilePersistenceTests.Save(store, 0));

    [TestMethod]
    [DataRow("en-US", "1.5|0.7|2.25|1|0.3|4.5")]
    [DataRow("de-DE", "1.5|0.7|2.25|1|0.3|4.5")]
    [DataRow("en-US", "1,5|0,7|2,25|1|0,3|4,5")]
    [DataRow("de-DE", "1,5|0,7|2,25|1|0,3|4,5")]
    [DataRow("en-US", "1\u066B5|0\u066B7|2\u066B25|1|0\u066B3|4\u066B5")]
    public void SensitivitiesReadTheSameInEveryLanguage(string culture, string written)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

        BackingStore store = LoadProfile(
            $"<DS4Windows><Sensitivity>{written}</Sensitivity></DS4Windows>");

        Assert.AreEqual(1.5, store.LSSens[0]);
        Assert.AreEqual(0.7, store.RSSens[0]);
        Assert.AreEqual(2.25, store.l2Sens[0]);
        Assert.AreEqual(1.0, store.r2Sens[0]);
        Assert.AreEqual(0.3, store.SXSens[0]);
        Assert.AreEqual(4.5, store.SZSens[0]);
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("de-DE")]
    [DataRow("fa-IR")]
    public void SensitivitiesAreWrittenWithADot(string culture)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        BackingStore store = new BackingStore();
        store.LSSens[0] = 1.5;

        StringAssert.Contains(ProfilePersistenceTests.Save(store, 0),
            "<Sensitivity>1.5|1|1|1|1|1</Sensitivity>");
    }

    [TestMethod]
    [DataRow("en-US", "0.70, 0.28, 1.00, 0.90")]
    [DataRow("de-DE", "0.70, 0.28, 1.00, 0.90")]
    [DataRow("en-US", "0,70, 0,28, 1,00, 0,90")]
    [DataRow("de-DE", "0,70, 0,28, 1,00, 0,90")]
    public void ACustomCurveIsTheSameInEveryLanguage(string culture, string written)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        BezierCurve curve = new BezierCurve();

        Assert.IsTrue(curve.InitBezierCurve(written, BezierCurve.AxisType.LSRS));

        BezierCurve expected = new BezierCurve();
        expected.InitBezierCurve(0.7, 0.28, 1.0, 0.9, BezierCurve.AxisType.LSRS);
        CollectionAssert.AreEqual(expected.arrayBezierLUT, curve.arrayBezierLUT);
    }

    [TestMethod]
    public void AnEmptyCustomCurveIsLinearAndNotTheLastProfilesCurve()
    {
        BackingStore store = LoadProfile("<DS4Windows>" +
            "<LSOutputCurveMode>custom</LSOutputCurveMode>" +
            "<LSOutputCurveCustom>0.70, 0.28, 1.00, 0.90</LSOutputCurveCustom></DS4Windows>");
        byte[] curved = store.lsOutBezierCurveObj[0].arrayBezierLUT.ToArray();

        store.ResetProfile(0);
        ProfilePersistenceTests.Load(store, 0, "<DS4Windows>" +
            "<LSOutputCurveMode>custom</LSOutputCurveMode></DS4Windows>");

        BezierCurve linear = new BezierCurve();
        linear.InitBezierCurve(0, 0, 0, 0, BezierCurve.AxisType.LSRS);
        CollectionAssert.AreNotEqual(curved, linear.arrayBezierLUT);
        CollectionAssert.AreEqual(linear.arrayBezierLUT,
            store.lsOutBezierCurveObj[0].arrayBezierLUT);
    }

    [TestMethod]
    [DataRow("en-US", "35.5")]
    [DataRow("de-DE", "35.5")]
    [DataRow("de-DE", "35,5")]
    [DataRow("en-US", "35,5")]
    public void AnOldGyroSmoothingWeightSurvivesTheMigration(string culture, string written)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        ProfileMigration migration = new ProfileMigration(
            "<DS4Windows config_version=\"3\"><GyroSmoothing>True</GyroSmoothing>" +
            $"<GyroSmoothingWeight>{written}</GyroSmoothingWeight>" +
            "<GyroMouseStickSmoothing>True</GyroMouseStickSmoothing>" +
            $"<GyroMouseStickSmoothingWeight>{written}</GyroMouseStickSmoothingWeight></DS4Windows>");
        migration.Migrate();
        BackingStore store = LoadProfile(migration.CurrentMigrationText);
        migration.Close();

        Assert.AreEqual(0.355, store.gyroMouseInfo[0].smoothingWeight, 1e-9);
        Assert.AreEqual(0.355, store.gyroMStickInfo[0].smoothWeight, 1e-9);
    }

    [TestMethod]
    public void AnOldGyroSmoothingSwitchWithoutAWeightUsesTheDefaultWeight()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        ProfileMigration migration = new ProfileMigration(
            "<DS4Windows config_version=\"3\"><GyroSmoothing>True</GyroSmoothing></DS4Windows>");
        migration.Migrate();
        BackingStore store = LoadProfile(migration.CurrentMigrationText);
        migration.Close();

        Assert.AreEqual(new GyroMouseInfo().smoothingWeight,
            store.gyroMouseInfo[0].smoothingWeight, 1e-9);
    }

    [TestMethod]
    [DataRow(45)]
    [DataRow(-45)]
    [DataRow(29)]
    [DataRow(180)]
    public void TouchRotationsKeepTheirAngleOverManySaves(int degrees)
    {
        BackingStore store = new BackingStore();
        store.touchpadRelMouse[0].rotation = degrees * Math.PI / 180.0;
        store.touchMStickInfo[0].rotationRad = degrees * Math.PI / 180.0;

        for (int i = 0; i < 5; i++) store = SaveAndLoad(store);

        Assert.AreEqual(degrees, store.touchpadRelMouse[0].rotation * 180.0 / Math.PI, 1e-4);
        Assert.AreEqual(degrees, store.touchMStickInfo[0].rotationRad * 180.0 / Math.PI, 1e-4);
    }

    [TestMethod]
    public void RotationsAlreadyCollapsedInAFileLoadAsTheyDidBefore()
    {
        // What beta 1 to 3 left of 45 degrees after one save. The real angle
        // is gone; the small one must not turn into something else.
        BackingStore store = LoadProfile("<DS4Windows>" +
            "<TouchRelMouseRotation>0.7853981633974483</TouchRelMouseRotation>" +
            "<TouchpadMouseStick><Rotation>0</Rotation></TouchpadMouseStick></DS4Windows>");

        Assert.AreEqual(0.7853981633974483 * Math.PI / 180.0,
            store.touchpadRelMouse[0].rotation, 1e-12);
        Assert.AreEqual(0.0, store.touchMStickInfo[0].rotationRad);
    }

    [TestMethod]
    public void ATouchMouseStickWithoutTrackballElementsKeepsTheDefaults()
    {
        BackingStore store = LoadProfile("<DS4Windows><TouchpadMouseStick>" +
            "<DeadZone>5</DeadZone></TouchpadMouseStick></DS4Windows>");

        Assert.AreEqual(5, store.touchMStickInfo[0].deadZone);
        Assert.AreEqual(TouchMouseStickInfo.TRACKBALL_MODE_DEFAULT, store.touchMStickInfo[0].trackballMode);
        Assert.AreEqual(TouchMouseStickInfo.TRACKBALL_FRICTION_DEFAULT, store.touchMStickInfo[0].trackballFriction);
    }

    [TestMethod]
    public void SeparateColourElementsAreReadEachOnTheirOwn()
    {
        BackingStore store = LoadProfile("<DS4Windows><Red>10</Red><Green>20</Green><Blue>30</Blue></DS4Windows>");

        DS4Color colour = store.lightbarSettingInfo[0].ds4winSettings.m_Led;
        Assert.AreEqual("10,20,30", $"{colour.red},{colour.green},{colour.blue}");
    }

    [TestMethod]
    public void AControlNamedTwiceUsesTheLastEntryInsteadOfRefusingTheProfile()
    {
        BackingStore store = LoadProfile("<DS4Windows>" +
            "<Control><Button><Cross>B Button</Cross><Cross>X Button</Cross></Button>" +
            "<Extras><Cross>1,2,0,0,0,0,0,0,0</Cross><Cross>3,4,0,0,0,0,0,0,0</Cross></Extras></Control>" +
            "<ShiftControl><Button><Circle Trigger=\"1\">A Button</Circle>" +
            "<Circle Trigger=\"2\">Y Button</Circle></Button></ShiftControl></DS4Windows>");

        DS4ControlSettings cross = store.GetDS4CSetting(0, DS4Controls.Cross);
        Assert.AreEqual(X360Controls.X, cross.action.actionBtn);
        Assert.AreEqual("3,4,0,0,0,0,0,0,0", cross.extras);
        DS4ControlSettings circle = store.GetDS4CSetting(0, DS4Controls.Circle);
        Assert.AreEqual(X360Controls.Y, circle.shiftAction.actionBtn);
        Assert.AreEqual(2, circle.shiftTrigger);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ShiftExtrasAreSavedAndStayOnTheShiftLayer(bool withBinding)
    {
        const string normal = "1,2,0,0,0,0,0,0,0";
        const string shifted = "200,100,1,10,20,30,0,0,0";
        BackingStore store = new BackingStore();
        store.ResetProfile(0);
        DS4ControlSettings cross = store.GetDS4CSetting(0, DS4Controls.Cross);
        cross.extras = normal;
        cross.shiftExtras = shifted;
        cross.shiftTrigger = 5;
        if (withBinding)
        {
            cross.shiftActionType = DS4ControlSettings.ActionType.Button;
            cross.shiftAction.actionBtn = X360Controls.B;
        }

        DS4ControlSettings loaded = SaveAndLoad(store).GetDS4CSetting(0, DS4Controls.Cross);

        Assert.AreEqual(normal, loaded.extras);
        Assert.AreEqual(shifted, loaded.shiftExtras);
        Assert.AreEqual(5, loaded.shiftTrigger);
        Assert.AreEqual(withBinding ? DS4ControlSettings.ActionType.Button :
            DS4ControlSettings.ActionType.Default, loaded.shiftActionType);
    }

    [TestMethod]
    public void AShiftLayerWithOnlyExtrasKeepsItsButtonInTheBindingWindow()
    {
        DS4ControlSettings setting = new DS4ControlSettings(DS4Controls.Cross)
        {
            shiftExtras = "200,100,0,0,0,0,0,0,0",
            shiftTrigger = 5,
        };

        new BindingWindowViewModel(Global.TEST_PROFILE_INDEX, setting).WriteBinds();

        Assert.AreEqual(5, setting.shiftTrigger);
        StringAssert.StartsWith(setting.shiftExtras, "200,100,");
    }

    [TestMethod]
    public void AClearedLightbarMacroIsRemovedFromTheProfile()
    {
        DS4ControlSettings setting = new DS4ControlSettings(DS4Controls.Cross)
        {
            LightbarMacroString = "True/255,255,255:100/Press/False",
        };
        BindingWindowViewModel window = new BindingWindowViewModel(Global.TEST_PROFILE_INDEX, setting);
        Assert.AreEqual(1, window.CurrentOutBind.LightbarMacro.Macro.Count);

        window.CurrentOutBind.LightbarMacro.Macro.Clear();
        window.WriteBinds();

        Assert.IsTrue(string.IsNullOrEmpty(setting.LightbarMacroString),
            setting.LightbarMacroString);
        Assert.AreEqual(0, setting.LightbarMacro.Macro.Count);
    }

    [TestMethod]
    public void AResetStopsTheLightbarMacroOfTheLastProfile()
    {
        DS4ControlSettings setting = new DS4ControlSettings(DS4Controls.Cross)
        {
            LightbarMacroString = "True/255,255,255:100/Press/False",
        };
        Assert.IsTrue(setting.LightbarMacro.Active);

        setting.Reset();

        Assert.IsFalse(setting.LightbarMacro.Active);
        Assert.AreEqual(0, setting.LightbarMacro.Macro.Count);
    }

    [TestMethod]
    [DataRow("SASteeringWheelEmulationCalibrate")]
    [DataRow("GyroCalibration")]
    public void ACalibrationActionKeepsItsHoldTime(string type)
    {
        BackingStore store = new BackingStore();
        store.actions.Clear();
        store.actions.Add(new SpecialAction("Calibrate", "Cross", type, "", 2.5));

        BackingStore loaded = SaveAndLoadActions(store);
        loaded = SaveAndLoadActions(loaded);

        Assert.AreEqual(1, loaded.actions.Count);
        Assert.AreEqual(2.5, loaded.actions[0].delayTime);
    }

    private static BackingStore SaveAndLoadActions(BackingStore store)
    {
        XmlSerializer serializer = new XmlSerializer(typeof(ActionsDTO));
        StringWriter text = new StringWriter();
        ActionsDTO written = new ActionsDTO();
        written.MapFrom(store);
        serializer.Serialize(text, written);

        BackingStore loaded = new BackingStore();
        loaded.actions.Clear();
        ((ActionsDTO)serializer.Deserialize(new StringReader(text.ToString()))).MapTo(loaded);
        return loaded;
    }

    [TestMethod]
    public void PermanentOutputSlotsFiveToEightAreRestored()
    {
        OutputSlotManager source = new OutputSlotManager();
        foreach (OutSlotDevice slot in source.OutputSlots)
        {
            slot.CurrentReserveStatus = OutSlotDevice.ReserveStatus.Permanent;
            slot.PermanentType = OutContType.ViiperDS4;
        }

        OutputSlotPersistDTO dto = new OutputSlotPersistDTO();
        dto.MapFrom(source);
        // An entry for a slot that does not exist is skipped.
        dto.SlotItems.Add(new OutputSlotSerializer { Index = 40, DeviceType = OutContType.ViiperDS4 });
        OutputSlotManager loaded = new OutputSlotManager();
        dto.MapTo(loaded);

        Assert.AreEqual(ControlService.CURRENT_DS4_CONTROLLER_LIMIT, loaded.OutputSlots.Length);
        foreach (OutSlotDevice slot in loaded.OutputSlots)
        {
            Assert.AreEqual(OutSlotDevice.ReserveStatus.Permanent, slot.CurrentReserveStatus,
                $"slot {slot.Index + 1}");
            Assert.AreEqual(OutContType.ViiperDS4, slot.PermanentType);
        }
    }
}
