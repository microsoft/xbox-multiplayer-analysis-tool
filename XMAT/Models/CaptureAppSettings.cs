// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.Models
{
    public static class CaptureAppSettings
    {
        private static readonly object WriteGate = new();
        private static long _nextWrite;
        private static long _lastWrite;

        internal class AppSettings
        {
            public AppSettings() { }

            internal AppSettings(CaptureAppModel model)
            {
                Preferences = model.PreferencesModel;

                CaptureDevices = new();

                foreach (var deviceContext in model.CaptureDeviceContexts)
                {
                    // note: we will not remember "unknown"/readonly devices since those probably
                    // came from some sort of import...
                    if (deviceContext.DeviceType == DeviceType.Unknown || deviceContext.IsReadOnly)
                        continue;

                    CaptureDevices.Add(new CaptureDevice
                    {
                        DeviceType = deviceContext.DeviceType,
                        DeviceName = deviceContext.DeviceName,
                        CaptureType = deviceContext.CaptureType,
                        IsSelected = deviceContext.IsSelected,
                        Parameters = deviceContext.CaptureController.Parameters
                    });
                }
            }

            internal void DeserializeTo(CaptureAppModel model) =>
                DeserializeTo(
                    model,
                    captureDevice => model.AddDeviceContext(
                        captureDevice.DeviceType,
                        captureDevice.DeviceName,
                        captureDevice.CaptureType,
                        false,
                        captureDevice.Parameters,
                        true),
                    message => PublicUtilities.AppLog(LogLevel.WARN, message));

            // addDevice adds a saved device's capture and logWarning logs; tests replace them.
            internal void DeserializeTo(CaptureAppModel model, Action<CaptureDevice> addDevice, Action<string> logWarning)
            {
                model.PreferencesModel.DeserializeFrom(Preferences);

                if (CaptureDevices == null || CaptureDevices.Count == 0)
                    return;

                foreach (var captureDevice in CaptureDevices)
                {
                    // Only a hand-edited file can save a device under the replay tab's name, which AddDeviceContext refuses:
                    // that entry is skipped, so XMAT still starts, with the other devices. Other failures still stop it.
                    if (CaptureAppModel.IsReplayContextName(captureDevice.DeviceName))
                    {
                        logWarning(
                            "A saved capture device was not restored: its name is reserved for the tab that replays " +
                            "are recorded in.");
                        continue;
                    }

                    addDevice(captureDevice);
                }
                var proxies = model.CaptureDeviceContexts
                    .Where(context => !context.IsReadOnly)
                    .Select(context => context.CaptureController)
                    .OfType<WebServiceDeviceCaptureController>().ToArray();
                foreach (var proxy in proxies)
                {
                    proxy.RestorePendingPort();
                }
                foreach (var proxy in proxies)
                {
                    proxy.RestoreCurrentPort(false);
                }
            }

            public class CaptureDevice
            {
                // maps to ICaptureDeviceContext.DeviceType
                public DeviceType DeviceType { get; set; }

                // maps to ICaptureDeviceContext.DeviceName
                public string DeviceName { get; set; }

                // maps to ICaptureDeviceContext.CaptureType
                public CaptureType CaptureType { get; set; }

                // maps to ICaptureDeviceContext.IsEnabled
                public bool IsSelected { get; set; }

                // maps to ICaptureDeviceContext.CaptureController.Parameters
                // NOTE: this is an 'object' because the parameters are
                // serialized/deserialized and the Json serializer
                // relies on this type to handle the reflection of derived
                // classes properly as per this document:
                // https://docs.microsoft.com/en-us/dotnet/standard/serialization/system-text-json-polymorphism
                public /*CaptureMethodParameters*/object Parameters { get; set; }
            }

            public List<CaptureDevice> CaptureDevices { get; set; }
            public AppPreferencesModel Preferences { get; set; }
        }

        internal static bool Serialize(CaptureAppModel model)
        {
            try
            {
                SerializeChecked(model);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Could not save application settings: {ex}");
                MessageWindow.Show(
                    Localization.GetLocalizedString("PROXY_SETTINGS_SAVE_FAILED", ex.Message),
                    Localization.GetLocalizedString("PROXY_CAPTURE_ERROR_TITLE"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        internal static void SerializeChecked(CaptureAppModel model)
        {
            var json = SerializeToJson(model);
            var sequence = Interlocked.Increment(ref _nextWrite);
            WriteSnapshot(GetSerializeFullPath(SettingsFileName, model), json, sequence);
        }

        internal static Task SerializeAsync(CaptureAppModel model)
        {
            var json = SerializeToJson(model);
            var sequence = Interlocked.Increment(ref _nextWrite);
            var path = GetSerializeFullPath(SettingsFileName, model);
            return Task.Run(() => WriteSnapshot(path, json, sequence));
        }

        private static string SerializeToJson(CaptureAppModel model)
        {
            model.PreferencesModel.Serialized();
            foreach (ICaptureDeviceContext captureDevice in model.CaptureDeviceContexts)
            {
                if (captureDevice.CaptureController.Parameters != null)
                {
                    (captureDevice.CaptureController.Parameters as ICaptureMethodParameters).Serialized();
                }
            }
            var serializedObject = new AppSettings(model);
            return JsonSerializer.Serialize<object>(serializedObject, new JsonSerializerOptions() { WriteIndented = true });
        }

        private static void WriteSnapshot(string path, string json, long sequence)
        {
            lock (WriteGate)
            {
                // A delayed background write must not overwrite a newer desktop snapshot.
                if (sequence <= _lastWrite)
                    return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                WriteSettingsFile(path, json);
                _lastWrite = sequence;
            }
        }

        internal static void WriteSettingsFile(string path, string json)
        {
            ApplicationServices.AtomicSettingsFile.Write(path, json, exception =>
                PublicUtilities.AppLog(LogLevel.ERROR, $"Could not remove temporary settings file: {exception}"));
        }

        internal static void Deserialize(CaptureAppModel model)
        {
            var fullSettingsPath = GetSerializeFullPath(SettingsFileName, model);
            string jsonText;

            try
            {
                jsonText = File.ReadAllText(fullSettingsPath);
            }
            catch (IOException)
            {
                // TODO: handle the IO exception
                return;
            }

            var serializedObject = JsonSerializer.Deserialize<AppSettings>(jsonText);
            if (serializedObject != null)
            {
                serializedObject.DeserializeTo(model);
            }
        }

        private const string SettingsFileName = "app-settings.json";

        private static string GetSerializeFullPath(string filename, ICaptureAppModel appModel)
        {
            return Path.Combine(PublicUtilities.StorageDirectoryPath, filename);
        }
    }
}
