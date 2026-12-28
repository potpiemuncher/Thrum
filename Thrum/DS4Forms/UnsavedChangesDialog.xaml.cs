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

using System.Windows;

namespace DS4WinWPF.DS4Forms
{
    /// <summary>
    /// Asks what to do with unsaved profile changes: save them, discard them, or
    /// stay in the editor.
    /// </summary>
    public partial class UnsavedChangesDialog : Window
    {
        public UnsavedChangesDialog(string profileName)
        {
            InitializeComponent();
            QuestionText.Text = string.IsNullOrWhiteSpace(profileName)
                ? "Save this new profile?"
                : $"Save your changes to \"{profileName}\"?";
        }

        /// <summary>Closing the question any other way keeps the editor
        /// open.</summary>
        public UnsavedChangesChoice Choice { get; private set; } =
            UnsavedChangesChoice.Cancel;

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            Choice = UnsavedChangesChoice.Save;
            DialogResult = true;
        }

        private void DiscardButton_Click(object sender, RoutedEventArgs e)
        {
            Choice = UnsavedChangesChoice.Discard;
            DialogResult = true;
        }
    }
}
