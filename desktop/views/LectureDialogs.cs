using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator
{
    // Dialogs for naming a recording and choosing its course; the save flow itself is in LectureSaving.
    public static class LectureDialogs
    {
        // Shows `content` with a primary and a close button. True if the primary one was chosen.
        public static async Task<bool> Ask(string title, Control content, string primary, string close = "取消",
            Control? focus = null, string? secondary = null, Action? secondaryClicked = null)
        {
            var owner = Shell.Main;
            bool result = false;
            var window = new Window
            {
                Title = title,
                SizeToContent = SizeToContent.WidthAndHeight,
                CanResize = false,
                ShowInTaskbar = false,
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                MinWidth = 380,
            };

            var primaryButton = new Button { Content = primary, IsDefault = true, MinWidth = 80 };
            primaryButton.Classes.Add("accent");
            primaryButton.Click += (s, e) =>
            {
                result = true;
                window.Close();
            };
            var closeButton = new Button { Content = close, IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) };
            closeButton.Click += (s, e) => window.Close();

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 20, 0, 0),
                Children = { primaryButton },
            };
            if (secondary != null)
            {
                var secondaryButton = new Button { Content = secondary, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) };
                secondaryButton.Click += (s, e) =>
                {
                    secondaryClicked?.Invoke();
                    window.Close();
                };
                buttons.Children.Add(secondaryButton);
            }
            buttons.Children.Add(closeButton);
            window.Content = new StackPanel
            {
                Margin = new Thickness(20),
                MaxWidth = 520,
                Children =
                {
                    new TextBlock { Text = title, Classes = { "title" } },
                    content,
                    buttons,
                },
            };
            window.Opened += (s, e) =>
            {
                (focus ?? primaryButton).Focus();
                if (focus is TextBox box)
                    box.SelectAll();
            };

            if (owner != null)
                await window.ShowDialog(owner);
            else
            {
                var closed = new TaskCompletionSource();
                window.Closed += (s, e) => closed.TrySetResult();
                window.Show();
                await closed.Task;
            }
            return result;
        }

        public static Task<bool> Confirm(string title, string message, string primary)
        {
            var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, LineHeight = 21 };
            return Ask(title, text, primary);
        }

        // true = also delete saved files, false = keep them, null = cancel. The default button keeps the files.
        public static async Task<bool?> AskDeleteSavedFiles()
        {
            var owner = Shell.Main;
            bool? result = null;
            var window = new Window
            {
                Title = "要不要同时删已保存的文件？",
                SizeToContent = SizeToContent.WidthAndHeight,
                CanResize = false,
                ShowInTaskbar = false,
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                MinWidth = 380,
            };

            var keepButton = new Button { Content = "保留文件", IsDefault = true, MinWidth = 80 };
            keepButton.Classes.Add("accent");
            keepButton.Click += (s, e) =>
            {
                result = false;
                window.Close();
            };
            var deleteButton = new Button
            {
                Content = "同时删除文件",
                MinWidth = 80,
                Margin = new Thickness(8, 0, 0, 0),
            };
            deleteButton.Click += (s, e) =>
            {
                result = true;
                window.Close();
            };
            var cancelButton = new Button
            {
                Content = "取消",
                IsCancel = true,
                MinWidth = 80,
                Margin = new Thickness(8, 0, 0, 0),
            };
            cancelButton.Click += (s, e) => window.Close();

            window.Content = new StackPanel
            {
                Margin = new Thickness(20),
                MaxWidth = 520,
                Children =
                {
                    new TextBlock { Text = window.Title, Classes = { "title" } },
                    new TextBlock
                    {
                        Text = "默认保留保存位置里的转录和笔记初稿。删除文件后无法恢复。",
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 420,
                        LineHeight = 21,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 20, 0, 0),
                        Children = { keepButton, deleteButton, cancelButton },
                    },
                },
            };
            window.Opened += (s, e) => keepButton.Focus();

            if (owner != null)
                await window.ShowDialog(owner);
            else
            {
                var closed = new TaskCompletionSource();
                window.Closed += (s, e) => closed.TrySetResult();
                window.Show();
                await closed.Task;
            }
            return result;
        }

        public static async Task<string?> AskText(string title, string label, string text)
        {
            var box = new TextBox { Text = text, MinWidth = 320 };
            var panel = new StackPanel
            {
                Children = { new TextBlock { Text = label, Classes = { "label" }, Margin = new Thickness(0, 0, 0, 6) }, box },
            };
            return await Ask(title, panel, "确定", focus: box) ? box.Text?.Trim() ?? string.Empty : null;
        }

        // Asks for the course and the name. Returns null if cancelled. With `discardText` there is a third button
        // whose answer has Discard set.
        public static async Task<NameAnswer?> AskName(string title, string course, string name,
            string primaryText, string closeText, string? discardText = null)
        {
            List<string> courses;
            try
            {
                courses = (await LectureStore.LoadCourses()).Select(c => c.Name).ToList();
            }
            catch (Exception)
            {
                courses = new List<string>();
            }

            var courseBox = new EditableCombo { ItemsSource = courses, Text = course, MinWidth = 320 };
            var nameBox = new TextBox { Text = name, MinWidth = 320 };
            var panel = new StackPanel
            {
                MinWidth = 340,
                Children =
                {
                    new TextBlock
                    {
                        Text = "本节课名称（也用作历史里的标题和文件名）",
                        Classes = { "label" },
                        Margin = new Thickness(0, 0, 0, 6),
                    },
                    nameBox,
                    new TextBlock { Text = "放进哪个课程文件夹（可直接输入新课程）", Classes = { "label" } },
                    courseBox,
                },
            };

            bool discard = false;
            bool saved = await Ask(title, panel, primaryText, closeText, nameBox, discardText, () => discard = true);
            if (discard)
                return new NameAnswer(course, name, true);
            if (!saved)
                return null;

            string newName = nameBox.Text?.Trim() ?? string.Empty;
            return new NameAnswer(LectureStore.CleanCourseName(courseBox.Text), newName.Length == 0 ? name : newName);
        }

        public static void ShowInFolder(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    string folder = Directory.Exists(path) ? path : LectureDocument.SaveFolder;
                    Directory.CreateDirectory(folder);
                    path = folder;
                }
                Shell.ShowInFolder(path);
            }
            catch (Exception ex)
            {
                SnackbarHost.Show("[ERROR] 打不开文件夹。", ex.Message, SnackbarType.Error, timeout: 2);
            }
        }
    }
}
