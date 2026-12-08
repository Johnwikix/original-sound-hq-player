using BassPlayerIpc.Shared;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services
{
    public partial class IpcService
    {
        private const long DeviceRefreshIntervalMs = 10_000;
        private readonly Lock _deviceEnumerationGate = new();
        private readonly DeviceEnumeration _wasapiEnumeration = new();
        private readonly DeviceEnumeration _asioEnumeration = new();

        private sealed class DeviceEnumeration
        {
            public Task<IReadOnlyList<(int id, string name, string endpoint)>>? Request { get; set; }
            public long CompletedAtMs { get; set; }
        }

        internal Task<IReadOnlyList<(int id, string name, string endpoint)>> GetOutputDeviceOptionsAsync(bool asio)
        {
            lock (_deviceEnumerationGate)
            {
                var token = _connectionStop.Token;
                if (token.IsCancellationRequested)
                    return Task.FromCanceled<IReadOnlyList<(int, string, string)>>(token);

                var enumeration = asio ? _asioEnumeration : _wasapiEnumeration;
                if (enumeration.Request is { } request &&
                    (!request.IsCompleted || Environment.TickCount64 - enumeration.CompletedAtMs < DeviceRefreshIntervalMs))
                    return request;

                return enumeration.Request = EnumerateDevicesAsync(enumeration, asio, token);
            }
        }

        private async Task<IReadOnlyList<(int id, string name, string endpoint)>> EnumerateDevicesAsync(
            DeviceEnumeration enumeration, bool asio, CancellationToken token)
        {
            try
            {
                await InitializingAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!IsConnected) throw new InvalidOperationException("Audio pipe is not connected.");

                // Page zero refreshes the worker's snapshot for this device type. The shared task
                // keeps a second request for the same type from restarting pagination.
                return await ReadDevicePagesAsync(asio, token).ConfigureAwait(false);
            }
            finally
            {
                // Throttle failures too. Time spent waiting for IPC does not consume the interval.
                lock (_deviceEnumerationGate)
                    enumeration.CompletedAtMs = Environment.TickCount64;
            }
        }

        private async Task<IReadOnlyList<(int id, string name, string endpoint)>> ReadDevicePagesAsync(
            bool asio, CancellationToken token)
        {
            var command = asio ? CommandId.GetAsioDevices : CommandId.GetWasapiDevices;
            var response = asio ? MessageTypeId.AsioDevices : MessageTypeId.WasapiDevices;
            var result = new List<(int id, string name, string endpoint)>();
            byte totalPages = 0;
            var responseBuffer = ArrayPool<byte>.Shared.Rent(IpcConstants.MaxDeviceResponseSize);
            try
            {
                byte[] request = new byte[BinarySerializer.GetDevicesRequestSize];
                for (byte page = 0; ; page++)
                {
                    BinarySerializer.WriteGetDevicesRequest(request, new GetDevicesRequest { Page = page });
                    var (type, length) = await SendWithResponseAsync(command, request, responseBuffer,
                        timeoutMs: 5000, token: token).ConfigureAwait(false);
                    if (type != response || length < BinarySerializer.DeviceListPageHeaderSize)
                        throw new InvalidOperationException($"Device enumeration {command} failed on page {page}.");

                    var payload = responseBuffer.AsSpan(0, length);
                    var (receivedPage, advertisedPages, count) = BinarySerializer.ReadDeviceListPageHeader(payload);
                    if (page == 0) totalPages = advertisedPages;
                    if (receivedPage != page || advertisedPages <= page || totalPages != advertisedPages)
                        throw new InvalidOperationException($"Invalid device enumeration page for {command}.");
                    int offset = BinarySerializer.DeviceListPageHeaderSize;
                    for (int i = 0; i < count; i++)
                    {
                        var (id, name, bytesRead) = BinarySerializer.ReadDeviceEntry(payload[offset..]);
                        if (bytesRead <= 0)
                            throw new InvalidOperationException($"Incomplete device entry for {command}.");
                        offset += bytesRead;
                        var (endpointIndex, endpoint, identityBytes) = BinarySerializer.ReadDeviceEntry(payload[offset..]);
                        if (identityBytes <= 0 || endpointIndex != id)
                            throw new InvalidOperationException($"Missing endpoint identity for {command}.");
                        result.Add((id, name, endpoint));
                        offset += identityBytes;
                    }
                    if (page + 1 == totalPages) return result.AsReadOnly();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(responseBuffer);
            }
        }
    }
}
