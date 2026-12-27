using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator
{
    // The configuration of the translation APIs other than the one in the settings page (per API several
    // configurations can be kept; the one shown is the one in use).
    public partial class ApiSettingWindow : Window
    {
        private enum Kind { Text, Number, Combo, ModelCombo }

        private record Field(string Label, string Property, Kind Kind = Kind.Text, string? Info = null,
            string[]? Options = null);

        private record Section(string Api, string Title, string Nav, Field[] Fields);

        private static readonly Section[] SECTIONS =
        {
            new("Ollama", "Ollama", "Ollama", new[]
            {
                new Field("模型名称", "ModelName"),
                new Field("温度", "Temperature", Kind.Number),
                new Field("接口地址", "ApiUrl", Info: "不需要手动加上`api/chat`后缀。"),
            }),
            new("LMStudio", "LMStudio", "LMStudio", new[]
            {
                new Field("模型名称", "ModelName", Kind.ModelCombo),
                new Field("温度", "Temperature", Kind.Number),
                new Field("接口地址（基础）", "ApiUrl",
                    Info: "填写以`api/v1`结尾的基础地址，对话和模型列表路径会自动补全。"),
            }),
            new("OpenAI", "DeepSeek / 通义千问 / Claude / Gemini / OpenAI 兼容接口", "DeepSeek / OpenAI 兼容", new[]
            {
                new Field("模型名称", "ModelName"),
                new Field("温度", "Temperature", Kind.Number, Info: "Claude 不使用这个设置。"),
                new Field("接口地址", "ApiUrl",
                    Info: "请填完整地址（通常以`v1/chat/completions`结尾），不要只填基础地址（通常只以`v1`结尾）。"),
                new Field("API Key", "ApiKey"),
            }),
            new("OpenRouter", "OpenRouter", "OpenRouter", new[]
            {
                new Field("模型名称", "ModelName"),
                new Field("温度", "Temperature", Kind.Number),
                new Field("API Key", "ApiKey"),
            }),
            new("DeepL", "DeepL", "DeepL", new[]
            {
                new Field("接口地址", "ApiUrl"),
                new Field("API Key", "ApiKey"),
            }),
            new("Youdao", "Youdao", "Youdao", new[]
            {
                new Field("接口地址", "ApiUrl"),
                new Field("APP Key", "AppKey"),
                new Field("APP Secret", "AppSecret"),
            }),
            new("MTranServer", "MTranServer", "MTranServer", new[]
            {
                new Field("源语言", "SourceLanguage", Kind.Combo, Options: new[] { "en", "ja", "fr", "ko", "de", "es", "it", "pt", "ru", "zh" }),
                new Field("接口地址", "ApiUrl"),
                new Field("API Key", "ApiKey"),
            }),
            new("Baidu", "Baidu", "Baidu", new[]
            {
                new Field("接口地址", "ApiUrl"),
                new Field("APP ID", "AppId"),
                new Field("APP Secret", "AppSecret"),
            }),
            new("LibreTranslate", "LibreTranslate", "LibreTranslate", new[]
            {
                new Field("接口地址", "ApiUrl"),
                new Field("API Key", "ApiKey"),
            }),
        };

        private static ApiSettingWindow? instance;

        private readonly Dictionary<string, Control> sectionControls = new();
        private readonly Dictionary<string, TextBlock> indexLabels = new();
        private readonly Dictionary<string, TextBlock> messageLabels = new();
        private readonly Dictionary<string, List<Action>> refreshers = new();
        private Button? selectedNav;
        private bool filling = false;

        public static void ShowSingle()
        {
            if (instance != null)
            {
                instance.Activate();
                return;
            }
            instance = new ApiSettingWindow();
            instance.Closed += (s, e) => instance = null;
            instance.Show();
        }

        public ApiSettingWindow()
        {
            InitializeComponent();
            var promptButton = AddNav("提示词", "Prompt");
            Sections.Children.Add(BuildPromptSection());
            foreach (var section in SECTIONS)
            {
                if (TranslateAPI.NO_CONFIG_APIS.Contains(section.Api) || !Translator.Setting.Configs.ContainsKey(section.Api))
                    continue;
                AddNav(section.Nav, section.Api);
                Sections.Children.Add(BuildSection(section));
                ShowConfig(section.Api);
            }
            SelectNav(promptButton);
            // The settings page edits the same configurations: coming back to this window shows them as they are.
            Activated += (s, e) =>
            {
                foreach (string api in refreshers.Keys)
                    ShowConfig(api);
            };
        }

        private Button AddNav(string text, string tag)
        {
            var button = new Button { Content = text, Tag = tag, Classes = { "navitem" } };
            button.Click += (s, e) =>
            {
                SelectNav(button);
                if (sectionControls.TryGetValue(tag, out var control))
                    control.BringIntoView();
            };
            NavPanel.Children.Add(button);
            return button;
        }

        private void SelectNav(Button button)
        {
            selectedNav?.Classes.Remove("current");
            button.Classes.Add("current");
            selectedNav = button;
        }

        // A card of the page: its title, then `content`.
        private static Border Card(string title, params Control[] content)
        {
            var panel = new StackPanel { Children = { new TextBlock { Text = title, Classes = { "title" } } } };
            panel.Children.AddRange(content);
            return new Border { Classes = { "card" }, Margin = new Thickness(0, 0, 0, 12), Child = panel };
        }

        private Control BuildPromptSection()
        {
            var box = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Text = Translator.Setting.Prompt,
            };
            box.TextChanging += (s, e) =>
            {
                string text = box.Text ?? string.Empty;
                if (text != Translator.Setting.Prompt)
                    Translator.Setting.Prompt = text;
            };
            var notes = new TextBlock
            {
                Classes = { "hint" },
                Inlines = new Avalonia.Controls.Documents.InlineCollection
                {
                    new Avalonia.Controls.Documents.Run("注意 1：") { FontWeight = FontWeight.SemiBold },
                    new Avalonia.Controls.Documents.Run("提示词里的 {0} 代表目标语言，请确保提示词中包含 {0}。"),
                    new Avalonia.Controls.Documents.Run("\n注意 2：") { FontWeight = FontWeight.SemiBold },
                    new Avalonia.Controls.Documents.Run("原文前后会加上标记符号（默认提示词里有说明），输出时需要去掉。"),
                },
            };
            var section = Card("提示词", box, notes);
            sectionControls["Prompt"] = section;
            return section;
        }

        private Control BuildSection(Section spec)
        {
            string api = spec.Api;
            var indexLabel = new TextBlock
            {
                Text = "1/1",
                MinWidth = 32,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            indexLabels[api] = indexLabel;
            var message = new TextBlock
            {
                Foreground = Brushes.OrangeRed,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            messageLabels[api] = message;

            var prior = new Button { Content = "‹", Classes = { "ghost" }, Width = 32, Padding = new Thickness(0) };
            ToolTip.SetTip(prior, "上一个配置");
            prior.Click += (s, e) => SwitchConfig(api, Translator.Setting.ConfigIndices[api] - 1);
            var next = new Button { Content = "›", Classes = { "ghost" }, Width = 32, Padding = new Thickness(0) };
            ToolTip.SetTip(next, "下一个配置");
            next.Click += (s, e) => SwitchConfig(api, Translator.Setting.ConfigIndices[api] + 1);
            var create = new Button { Content = "新建" };
            create.Click += (s, e) => NewConfig(api);
            var delete = new Button { Content = "删除", Margin = new Thickness(8, 0, 0, 0) };
            delete.Click += (s, e) => DeleteConfig(api);

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            header.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock
                    {
                        Text = "当前配置", FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0),
                    },
                    prior, indexLabel, next,
                },
            });
            Grid.SetColumn(message, 1);
            header.Children.Add(message);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { create, delete } };
            Grid.SetColumn(actions, 2);
            header.Children.Add(actions);

            // Every field leaves 12 to its right and below it: taken back for those at the edges.
            var fields = new WrapPanel { Margin = new Thickness(0, 0, -12, -12) };
            refreshers[api] = new List<Action>();
            foreach (var field in spec.Fields)
                fields.Children.Add(BuildField(api, field));

            var section = Card(spec.Title, header,
                new Border { Classes = { "divider" }, Margin = new Thickness(0, 12) }, fields);
            sectionControls[api] = section;
            return section;
        }

        private Control BuildField(string api, Field field)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            label.Children.Add(new TextBlock { Text = field.Label, FontWeight = FontWeight.Medium });
            if (field.Info != null)
            {
                var info = new TextBlock { Text = "（?）", Classes = { "secondary" } };
                ToolTip.SetTip(info, field.Info);
                label.Children.Add(info);
            }

            Control editor;
            switch (field.Kind)
            {
                case Kind.Number:
                    {
                        var box = new NumericUpDown
                        {
                            Width = 96,
                            Minimum = 0,
                            Maximum = 2,
                            Increment = 0.1m,
                            FormatString = "0.0#",
                        };
                        box.ValueChanged += (s, e) =>
                        {
                            if (!filling && box.Value is decimal value)
                                SetProperty(api, field.Property, (double)value);
                        };
                        refreshers[api].Add(() => box.Value = Convert.ToDecimal(GetProperty(api, field.Property) ?? 1.0));
                        editor = box;
                        break;
                    }
                case Kind.Combo:
                case Kind.ModelCombo:
                    {
                        var box = new EditableCombo { Width = field.Kind == Kind.Combo ? 130 : 250 };
                        if (field.Options != null)
                            box.ItemsSource = field.Options;
                        box.TextEdited += text =>
                        {
                            if (!filling)
                                SetProperty(api, field.Property, text);
                        };
                        refreshers[api].Add(() => box.Text = GetProperty(api, field.Property) as string ?? string.Empty);
                        editor = box;
                        if (field.Kind == Kind.ModelCombo)
                        {
                            var load = new Button { Content = "加载模型", Margin = new Thickness(8, 0, 0, 0) };
                            var result = new TextBlock
                            {
                                Classes = { "secondary" },
                                Margin = new Thickness(8, 0, 0, 0),
                                VerticalAlignment = VerticalAlignment.Center,
                            };
                            load.Click += async (s, e) => await LoadModels(api, box, load, result);
                            editor = new StackPanel { Orientation = Orientation.Horizontal, Children = { box, load, result } };
                        }
                        break;
                    }
                default:
                    {
                        var box = new TextBox { Width = field.Property == "ModelName" ? 160 : 200 };
                        // Not `TextChanged`: that one is posted and arrives after `filling` is over.
                        box.TextChanging += (s, e) =>
                        {
                            if (!filling)
                                SetProperty(api, field.Property, box.Text ?? string.Empty);
                        };
                        refreshers[api].Add(() => box.Text = GetProperty(api, field.Property) as string ?? string.Empty);
                        if (IsSecret(field.Property))
                        {
                            box.PasswordChar = '●';
                            var reveal = new Button { Content = "显示", Margin = new Thickness(8, 0, 0, 0) };
                            reveal.Click += (s, e) =>
                            {
                                bool hidden = box.PasswordChar != '\0';
                                box.PasswordChar = hidden ? '\0' : '●';
                                reveal.Content = hidden ? "隐藏" : "显示";
                            };
                            editor = new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Children = { box, reveal },
                            };
                        }
                        else
                            editor = box;
                        break;
                    }
            }

            return new StackPanel
            {
                Margin = new Thickness(0, 0, 12, 12),
                Children = { label, editor },
            };
        }

        private static bool IsSecret(string property) =>
            property is "ApiKey" or "AppKey" or "AppSecret";

        private async Task LoadModels(string api, EditableCombo box, Button button, TextBlock result)
        {
            string baseUrl = (Translator.Setting[api] as LMStudioConfig)?.ApiUrl ?? "";
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                result.Text = "请先填写接口地址。";
                return;
            }

            button.IsEnabled = false;
            try
            {
                var models = await ModelsApiService.FetchModelsAsync(api, baseUrl);
                box.ItemsSource = models.Select(model => model.Id).ToList();
                result.Text = models.Count > 0 ? $"已加载 {models.Count} 个模型。" : "没有找到模型或无法连接，请确认服务已启动。";
            }
            finally
            {
                button.IsEnabled = true;
            }
        }

        private static PropertyInfo? Property(string api, string name) => Translator.Setting[api].GetType().GetProperty(name);

        private static object? GetProperty(string api, string name) => Property(api, name)?.GetValue(Translator.Setting[api]);

        private static void SetProperty(string api, string name, object value)
        {
            var property = Property(api, name);
            if (property == null)
                return;
            var config = Translator.Setting[api];
            if (!Equals(property.GetValue(config), value))
                property.SetValue(config, value);
        }

        private void NewConfig(string api)
        {
            var configs = Translator.Setting.Configs[api];
            int configIndex = Translator.Setting.ConfigIndices[api];

            var type = Type.GetType($"LiveCaptionsTranslator.models.{api}Config");
            if (type == null || Activator.CreateInstance(type) is not TranslateAPIConfig config)
                return;
            configs.Insert(configIndex + 1, config);
            SwitchConfig(api, configIndex + 1);

            Translator.Setting.OnPropertyChanged("Configs");
        }

        private void DeleteConfig(string api)
        {
            var configs = Translator.Setting.Configs[api];
            int configIndex = Translator.Setting.ConfigIndices[api];

            if (configs.Count <= 1)
            {
                messageLabels[api].Text = "至少要保留一个配置。";
                return;
            }
            if (configIndex < 0 || configIndex >= configs.Count)
                return;
            configs.RemoveAt(configIndex);
            SwitchConfig(api, Math.Max(0, Math.Min(configs.Count - 1, configIndex)));

            Translator.Setting.OnPropertyChanged("Configs");
        }

        private void SwitchConfig(string api, int index)
        {
            if (index < 0 || index >= Translator.Setting.Configs[api].Count)
                return;

            if (Translator.Setting.ConfigIndices[api] != index)
                Translator.Setting.ConfigIndices[api] = index;
            if (messageLabels.TryGetValue(api, out var message))
                message.Text = string.Empty;
            ShowConfig(api);
            Translator.Setting.OnPropertyChanged(null);
        }

        // Shows the configuration in use: its position among the saved ones and its fields.
        private void ShowConfig(string api)
        {
            if (indexLabels.TryGetValue(api, out var indexLabel))
                indexLabel.Text = $"{Translator.Setting.ConfigIndices.GetValueOrDefault(api) + 1}/" +
                                  $"{Translator.Setting.Configs[api].Count}";

            filling = true;
            try
            {
                foreach (var refresh in refreshers.GetValueOrDefault(api) ?? new List<Action>())
                    refresh();
            }
            finally
            {
                filling = false;
            }
        }
    }
}
