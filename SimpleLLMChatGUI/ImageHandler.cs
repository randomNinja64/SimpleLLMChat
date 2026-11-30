using System;
using Microsoft.Win32;

namespace SimpleLLMChatGUI
{
    public class ImageHandler
    {
        public bool IsImageAttached { get; private set; }
        public string AttachedImagePath { get; private set; }

        public event Action ImageSelected;
        public event Action ImageDetached;

        public bool SelectImage()
        {
            OpenFileDialog openFileDialog = new OpenFileDialog();
            openFileDialog.Title = "Select an image";
            openFileDialog.Filter = "Image Files|*.png;*.jpg;*.jpeg;*.gif";

            if (openFileDialog.ShowDialog() == true)
            {
                AttachImage(openFileDialog.FileName);
                return true;
            }

            return false;
        }

        /// <summary>Attaches <paramref name="path"/> without asking (a chat's draft coming back into view).</summary>
        public void AttachImage(string path)
        {
            AttachedImagePath = path;
            IsImageAttached = true;
            ImageSelected?.Invoke();
        }

        public void DetachImage()
        {
            IsImageAttached = false;
            AttachedImagePath = null;
            ImageDetached?.Invoke();
        }
    }
}