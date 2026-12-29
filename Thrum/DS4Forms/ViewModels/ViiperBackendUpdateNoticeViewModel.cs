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
using System.ComponentModel;

namespace DS4WinWPF.DS4Forms.ViewModels
{
    /// <summary>
    /// The notice above the pages that the installed VIIPER backend is older
    /// than the one this version uses. Not a dialog: at logon Thrum starts
    /// minimised, and nobody answers one there.
    ///
    /// <para>Only a state the user can change shows it. A backend or a driver
    /// this version does not know is mentioned in Settings and otherwise left
    /// alone.</para>
    /// </summary>
    public sealed class ViiperBackendUpdateNoticeViewModel : INotifyPropertyChanged
    {
        private ViiperInstallerDecision<ViiperBackendUpdateAction> decision;
        private bool dismissed;
        private bool busy;
        private bool announced;

        public event PropertyChangedEventHandler PropertyChanged;

        private bool Offers => BackendOnly ||
            decision?.Action == ViiperBackendUpdateAction.DriverNeedsSetup;

        /// <summary>False when the driver has to be updated too, which takes
        /// the full setup with administrator rights.</summary>
        public bool BackendOnly =>
            decision?.Action == ViiperBackendUpdateAction.Update;

        public bool IsVisible => Offers && !dismissed;

        /// <summary>Colours the banner, see BridgeInlineBannerStyle.</summary>
        public string Severity => "Limited";

        public string Headline => "VIIPER backend update";

        public string Text => (decision?.Summary ?? string.Empty) + (BackendOnly
            ? " Updating downloads about 5 MB, disconnects virtual controllers " +
              "and restarts " + ProductInfo.ProductName + "."
            : string.Empty);

        public string ActionText => busy ? "Updating..."
            : BackendOnly ? "Update now" : "Install / Repair";

        public bool CanAct => !busy;

        /// <summary>True while a setup started from the notice runs.</summary>
        public bool IsBusy
        {
            get => busy;
            set
            {
                busy = value;
                RaiseAllChanged();
            }
        }

        /// <summary>
        /// What the status line in Settings adds. Stays after "Later", and also
        /// names what the notice does not offer to change.
        /// </summary>
        public string StatusSuffix => Offers ||
            decision?.Action == ViiperBackendUpdateAction.LeaveUnrecognised
                ? " " + decision.Summary : string.Empty;

        /// <returns>
        /// True the first time the notice has something to offer, for the log.
        /// </returns>
        public bool Apply(ViiperInstallerDecision<ViiperBackendUpdateAction> value)
        {
            decision = value;
            RaiseAllChanged();
            bool first = Offers && !announced;
            announced |= Offers;
            return first;
        }

        /// <summary>"Later": gone until the next start of the app.</summary>
        public void Dismiss()
        {
            dismissed = true;
            RaiseAllChanged();
        }

        private void RaiseAllChanged() => PropertyChanged?.Invoke(this,
            new PropertyChangedEventArgs(string.Empty));
    }
}
