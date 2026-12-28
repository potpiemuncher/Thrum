using System.Collections.Generic;
using DS4Windows;
using DS4WinWPF.DS4Forms.ViewModels.Util;

namespace DS4WinWPF.DS4Forms.ViewModels.SpecialActions;

public class SpecialActionViewModel : NotifyDataErrorBase
{
    private double holdInterval;
    public double HoldInterval { get => holdInterval; set => holdInterval = value; }
    private int actionIndex;

    public SpecialActionViewModel(int actionIndex)
    {
        this.actionIndex = actionIndex;
    }

    public void LoadAction(SpecialAction action)
    {
        holdInterval = action.delayTime;
    }

    public bool SaveAction(SpecialAction action, bool edit = false)
    {
        return Global.SaveAction(action.name, action.controls, actionIndex, $"{holdInterval.ToString("#.##", Global.configFileDecimalCulture)}", edit, holdInterval);
    }

    public override bool IsValid(SpecialAction action)
    {
        ClearOldErrors();

        bool valid = true;
        List<string> holdIntervalErrors = new List<string>();

        if (holdInterval < 0 || holdInterval > 60)
        {
            valid = false;
            holdIntervalErrors.Add("Enter a hold time between 0 and 60 seconds, then save again.");
            errors["HoldInterval"] = holdIntervalErrors;
            RaiseErrorsChanged("HoldInterval");
        }

        return valid;
    }

    public override void ClearOldErrors()
    {
        if (errors.Count > 0)
        {
            errors.Clear();
            RaiseErrorsChanged("HoldInterval");
        }
    }
}