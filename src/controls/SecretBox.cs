using System.Windows;
using System.Windows.Controls;

namespace LiveCaptionsTranslator
{
    // An API key: hidden by default, with a button that shows or hides it.
    public class SecretBox : UserControl
    {
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
            nameof(Text), typeof(string), typeof(SecretBox),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnTextChanged));

        private readonly PasswordBox hidden = new();
        private readonly TextBox shown = new();
        private readonly Button toggle = new();
        private bool filling;
        private bool revealed;

        public event RoutedEventHandler? TextChanged;

        public string Text
        {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value ?? string.Empty);
        }

        public SecretBox()
        {
            hidden.PasswordChanged += Hidden_PasswordChanged;
            shown.TextChanged += Shown_TextChanged;
            shown.Visibility = Visibility.Collapsed;
            toggle.Content = "显示";
            toggle.Padding = new Thickness(10, 4, 10, 4);
            toggle.Margin = new Thickness(8, 0, 0, 0);
            toggle.Click += Toggle_Click;
            toggle.Focusable = false;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(shown, 0);
            Grid.SetColumn(hidden, 0);
            Grid.SetColumn(toggle, 1);
            grid.Children.Add(shown);
            grid.Children.Add(hidden);
            grid.Children.Add(toggle);
            Content = grid;
            Focusable = false;
        }

        private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SecretBox box)
                box.ShowText(e.NewValue as string ?? string.Empty);
        }

        private void ShowText(string text)
        {
            if (filling)
                return;
            filling = true;
            try
            {
                if (hidden.Password != text)
                    hidden.Password = text;
                if (shown.Text != text)
                    shown.Text = text;
            }
            finally
            {
                filling = false;
            }
        }

        private void Hidden_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (filling)
                return;
            Take(hidden.Password);
        }

        private void Shown_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (filling)
                return;
            Take(shown.Text ?? string.Empty);
        }

        private void Take(string text)
        {
            filling = true;
            try
            {
                Text = text;
                if (hidden.Password != text)
                    hidden.Password = text;
                if (shown.Text != text)
                    shown.Text = text;
            }
            finally
            {
                filling = false;
            }
            TextChanged?.Invoke(this, new RoutedEventArgs());
        }

        private void Toggle_Click(object sender, RoutedEventArgs e)
        {
            revealed = !revealed;
            hidden.Visibility = revealed ? Visibility.Collapsed : Visibility.Visible;
            shown.Visibility = revealed ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = revealed ? "隐藏" : "显示";
            if (revealed)
            {
                shown.Focus();
                shown.CaretIndex = shown.Text.Length;
            }
            else
                hidden.Focus();
        }
    }
}
