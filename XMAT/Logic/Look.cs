// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace XMAT
{
    // Whether the application shows the new visual design or the original one. Shared XAML reads it through
    // LookExtension, so switching updates open views without reloading them.
    public sealed class LookState : INotifyPropertyChanged
    {
        private bool _isNewLook = true;

        public static LookState Current { get; } = new();

        public event PropertyChangedEventHandler PropertyChanged;

        public bool IsNewLook
        {
            get => _isNewLook;
            set
            {
                IsChosen = true;
                if (_isNewLook != value)
                {
                    _isNewLook = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsNewLook)));
                }
            }
        }

        // Whether IsNewLook has been set, as MainWindow sets it from the user's preferences. Until then it is only the
        // default, so a message at startup shows in the Windows message box, which the original look keeps.
        internal bool IsChosen { get; private set; }
    }

    // Chooses a property value for the new or the original look, for example
    // Margin="{app:Look New='0,0,12,0', Original='20,0'}". Text values are converted to the property's type, and the
    // value follows LookState when the look changes. Use it on element properties, not on Setter values; resources
    // that differ by look are defined under the same key in Looks/NewLook.xaml and Looks/OriginalLook.xaml instead.
    //
    // NewToken gives the new look a design token rather than a number, so the value follows the token: one token, such
    // as Margin="{app:Look NewToken=GroupGap, Original='0,0,0,10'}", or a thickness built side by side from the spacing
    // scale (Styles/Spacing.xaml), written as a Thickness is, such as Padding="{app:Look NewToken='0,SpaceM,0,SpaceXS',
    // Original=5}". As with DynamicResource, the element finds the token, and a change to it, such as Comfort view's
    // tighter spacing, shows at once.
    [MarkupExtensionReturnType(typeof(object))]
    public sealed class LookExtension : MarkupExtension
    {
        public object New { get; set; }

        public object Original { get; set; }

        public string NewToken { get; set; }

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            var target = serviceProvider?.GetService(typeof(IProvideValueTarget)) as IProvideValueTarget;
            Type type = target?.TargetProperty switch
            {
                DependencyProperty property => property.PropertyType,
                PropertyInfo property => property.PropertyType,
                _ => typeof(object)
            };

            if (NewToken != null)
            {
                return ProvideToken(serviceProvider, target, type);
            }

            var binding = new Binding(nameof(LookState.IsNewLook))
            {
                Source = LookState.Current,
                Mode = BindingMode.OneWay,
                Converter = new LookValueConverter(ToType(New, type), ToType(Original, type))
            };
            return binding.ProvideValue(serviceProvider);
        }

        // The new look's value is the token's, held on the element by a resource reference, and the original look's is
        // Original.
        private object ProvideToken(IServiceProvider serviceProvider, IProvideValueTarget target, Type type)
        {
            if (New != null)
            {
                throw new InvalidOperationException("Give the new look either New or NewToken, not both.");
            }

            // A setter's value can't be one that each element finds for itself.
            if (target?.TargetObject is SetterBase)
            {
                throw new InvalidOperationException("A Setter can't take NewToken. Give the style the original look's value, " +
                    "and the new look the token with DynamicResource in a trigger on IsNewLook.");
            }

            // In a template, WPF first passes a placeholder that every element the template creates shares; asked again
            // for each of those elements, this finds the token from the element.
            if (target?.TargetObject is not (FrameworkElement or FrameworkContentElement))
            {
                return this;
            }

            var token = new TokenValue(NewToken, type);
            var binding = new MultiBinding
            {
                Mode = BindingMode.OneWay,
                Converter = new TokenValueConverter(token, ToType(Original, type))
            };
            binding.Bindings.Add(new Binding(nameof(LookState.IsNewLook)) { Source = LookState.Current, Mode = BindingMode.OneWay });
            foreach (string key in token.Keys)
            {
                DependencyProperty holder = LookTokens.Holder(key);
                switch (target.TargetObject)
                {
                    case FrameworkElement element:
                        element.SetResourceReference(holder, key);
                        break;
                    case FrameworkContentElement element:
                        element.SetResourceReference(holder, key);
                        break;
                }

                binding.Bindings.Add(new Binding
                {
                    Path = new PropertyPath(holder),
                    RelativeSource = RelativeSource.Self,
                    Mode = BindingMode.OneWay
                });
            }

            return binding.ProvideValue(serviceProvider);
        }

        internal static object ToType(object value, Type type)
        {
            if (value is not string text || type == typeof(string) || type == typeof(object))
            {
                return value;
            }

            if (type == typeof(double) && string.Equals(text.Trim(), "Auto", StringComparison.OrdinalIgnoreCase))
            {
                return double.NaN;
            }

            return TypeDescriptor.GetConverter(type).ConvertFromInvariantString(text);
        }

        private sealed class LookValueConverter : IValueConverter
        {
            private readonly object _newValue;
            private readonly object _originalValue;

            internal LookValueConverter(object newValue, object originalValue)
            {
                _newValue = newValue;
                _originalValue = originalValue;
            }

            public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
                value is false ? _originalValue : _newValue;

            public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
                throw new NotSupportedException();
        }

        // A NewToken value: one token, or a thickness written as a Thickness is, with one, two or four sides, each a
        // token of the spacing scale or a number.
        private sealed class TokenValue
        {
            private readonly string[] _parts;
            private readonly Type _type;

            internal TokenValue(string text, Type type)
            {
                _parts = text.Split(',').Select(part => part.Trim()).ToArray();
                _type = type;
                if (_parts.Length is not (1 or 2 or 4) || _parts.Any(part => part.Length == 0))
                {
                    throw new FormatException($"NewToken='{text}' isn't one token or a thickness of one, two or four sides.");
                }

                if (type != typeof(Thickness) && (_parts.Length > 1 || (type != typeof(double) && type != typeof(GridLength))))
                {
                    throw new InvalidOperationException($"NewToken='{text}' can't give a {type.Name}.");
                }

                Keys = _parts.Where(part => !IsNumber(part, out _)).Distinct(StringComparer.Ordinal).ToArray();
            }

            // The tokens it names, in the order their values are passed to Compose.
            internal string[] Keys { get; }

            // The value from the tokens' values, or UnsetValue while one of them isn't found.
            internal object Compose(IReadOnlyList<object> values)
            {
                if (_parts.Length == 1)
                {
                    object value = IsNumber(_parts[0], out double number) ? number : values[0];
                    return (value, _type) switch
                    {
                        (Thickness thickness, Type type) when type == typeof(Thickness) => thickness,
                        (double size, Type type) when type == typeof(Thickness) => new Thickness(size),
                        (double size, Type type) when type == typeof(double) => size,
                        (double size, Type type) when type == typeof(GridLength) => new GridLength(size),
                        _ => DependencyProperty.UnsetValue
                    };
                }

                var sides = new double[_parts.Length];
                for (int index = 0; index < _parts.Length; index++)
                {
                    if (IsNumber(_parts[index], out double number))
                    {
                        sides[index] = number;
                    }
                    else if (values[Array.IndexOf(Keys, _parts[index])] is double size)
                    {
                        sides[index] = size;
                    }
                    else
                    {
                        return DependencyProperty.UnsetValue;
                    }
                }

                return sides.Length == 2
                    ? new Thickness(sides[0], sides[1], sides[0], sides[1])
                    : new Thickness(sides[0], sides[1], sides[2], sides[3]);
            }

            private static bool IsNumber(string part, out double number) =>
                double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }

        private sealed class TokenValueConverter : IMultiValueConverter
        {
            private readonly TokenValue _token;
            private readonly object _originalValue;

            internal TokenValueConverter(TokenValue token, object originalValue)
            {
                _token = token;
                _originalValue = originalValue;
            }

            // The look first, then the tokens' values in the order of TokenValue.Keys.
            public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
                values[0] is false ? _originalValue : _token.Compose(values.Skip(1).ToArray());

            public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
                throw new NotSupportedException();
        }
    }

    // The attached properties that hold the tokens NewToken names on the elements that take them, one for each token,
    // each set with a resource reference as DynamicResource sets a property.
    internal static class LookTokens
    {
        private static readonly Dictionary<string, DependencyProperty> Holders = new(StringComparer.Ordinal);

        internal static DependencyProperty Holder(string key)
        {
            lock (Holders)
            {
                if (!Holders.TryGetValue(key, out DependencyProperty holder))
                {
                    holder = DependencyProperty.RegisterAttached("Token" + key, typeof(object), typeof(LookTokens));
                    Holders.Add(key, holder);
                }

                return holder;
            }
        }
    }
}
