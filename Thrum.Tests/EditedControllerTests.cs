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

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DS4Windows;
using DS4Windows.InputDevices;
using DS4WinWPF.DS4Forms.ViewModels;

namespace DS4WindowsTests;

[TestClass]
public class EditedControllerTests
{
    [TestMethod]
    public void MacrosAreRecordedFromTheEditedController()
    {
        var none = new DS4Device[ControlService.MAX_DS4_CONTROLLER_COUNT];
        Assert.AreEqual(2, RecordBoxViewModel.RecordingSlot(2, none),
            "Another controller must not be recorded when this one is off.");
        Assert.AreEqual(0, RecordBoxViewModel.RecordingSlot(Global.TEST_PROFILE_INDEX, none));

        // Editing from the Profiles page has no controller of its own.
        var third = new DS4Device[ControlService.MAX_DS4_CONTROLLER_COUNT];
        third[2] = (DS4Device)RuntimeHelpers.GetUninitializedObject(typeof(DualSenseDevice));
        GC.SuppressFinalize(third[2]);
        Assert.AreEqual(2, RecordBoxViewModel.RecordingSlot(Global.TEST_PROFILE_INDEX, third));
    }

    [TestMethod]
    public void ControlsAreFoundByNameInTheMappingList()
    {
        var list = new MappingListViewModel(Global.TEST_PROFILE_INDEX, OutContType.ViiperX360);
        foreach ((DS4Controls control, int index) in list.ControlIndexMap)
        {
            Assert.AreEqual(control, list.Mappings[index].Control);
        }

        Assert.IsFalse(list.ControlIndexMap.ContainsKey(DS4Controls.None));

        // Written-out positions went stale when rows were added: the two back
        // paddles were swapped and pressing the touchpad opened Capture.
        string editor = File.ReadAllText(UiSource.PathOf("Thrum", "DS4Forms", "ProfileEditor.xaml.cs"));
        StringAssert.Contains(editor, "hoverIndexes[brpConBtn] = mappingListVM.ControlIndexMap[DS4Controls.BRP];");
        StringAssert.Contains(editor, "hoverIndexes[blpConBtn] = mappingListVM.ControlIndexMap[DS4Controls.BLP];");
        StringAssert.Contains(editor, "hoverIndexes[gyroXNBtn] = mappingListVM.ControlIndexMap[DS4Controls.GyroXNeg];");
        Assert.IsFalse(Regex.IsMatch(editor, @"case DS4Controls\.\w+: index = \d+"));
    }
}
