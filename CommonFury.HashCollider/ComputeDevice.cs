using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace CommonFury.Hashing;

// Keep the layout in sync with Tile in Collider.hlsl.
internal readonly record struct DispatchParameters(
    uint Width, uint Split, uint TargetCount, uint BucketMask,
    uint LeftCount, uint RightCount, uint Capacity, uint MaxBytes,
    uint MinBytes, uint Middle, uint ClearTable);

internal readonly record struct Hit(uint Left, uint Right, uint Center) : IComparable<Hit>
{
    public int CompareTo(Hit other)
    {
        int order = Left.CompareTo(other.Left);
        return order != 0 ? order : Right.CompareTo(other.Right);
    }
}

internal sealed class ComputeDevice : IDisposable
{
    private readonly Stack<IDisposable> owned = new();
    private readonly ID3D12Device device;
    private readonly ID3D12CommandQueue queue;
    private readonly ID3D12CommandAllocator allocator;
    private readonly ID3D12GraphicsCommandList commands;
    private readonly ID3D12RootSignature root;
    private readonly ID3D12Fence fence;
    private readonly AutoResetEvent completed;
    private readonly ID3D12PipelineState clear, scan;
    private readonly ID3D12PipelineState? build, join;
    private ulong serial;

    internal string Name { get; }
    internal const int Capacity = 4096;
    private const int OutputBytes = 8 + Capacity * 12;
    private readonly ID3D12Resource output, readback;

    internal ComputeDevice(ColliderAlgorithm algorithm, int index)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DirectCompute requires Windows.");
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        try
        {
            using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory6>(false);
            using var adapter = GetAdapter(factory, index);
            Name = adapter.Description1.Description;
            D3D12.D3D12CreateDevice(adapter, FeatureLevel.Level_11_0, out ID3D12Device? created).CheckError();
            device = Own(created!);
            if (device.CheckHighestShaderModel(ShaderModel.Model6_0) < ShaderModel.Model6_0)
                throw new PlatformNotSupportedException("Shader Model 6.0 is required.");
            if (algorithm == ColliderAlgorithm.Murmur64 && !device.Options1.Int64ShaderOps)
                throw new PlatformNotSupportedException("Murmur64 requires 64-bit integer shader operations.");

            queue = Own(device.CreateCommandQueue(CommandListType.Compute));
            allocator = Own(device.CreateCommandAllocator(CommandListType.Compute));
            commands = Own(device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Compute, allocator, null));
            commands.Close();
            fence = Own(device.CreateFence<ID3D12Fence>(0));
            completed = Own(new AutoResetEvent(false));
            RootParameter1 View(RootParameterType type, uint slot) =>
                new(type, new RootDescriptor1(slot, 0, RootDescriptorFlags.DataVolatile), ShaderVisibility.All);
            root = Own(device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [
                new(new RootConstants(0, 0, 11), ShaderVisibility.All),
                View(RootParameterType.ShaderResourceView, 0),
                View(RootParameterType.ShaderResourceView, 1),
                View(RootParameterType.ShaderResourceView, 2),
                View(RootParameterType.UnorderedAccessView, 0),
                View(RootParameterType.UnorderedAccessView, 1)
            ])));
            clear = Kernel("Clear");
            scan = Kernel(algorithm == ColliderAlgorithm.Joaat ? "Scan" : "Murmur");
            if (algorithm == ColliderAlgorithm.Joaat)
            {
                build = Kernel("Build");
                join = Kernel("Join");
            }
            output = Own(Buffer(OutputBytes, HeapType.Default, ResourceStates.UnorderedAccess));
            readback = Own(Buffer(OutputBytes, HeapType.Readback, ResourceStates.CopyDest));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static IDXGIAdapter1 GetAdapter(IDXGIFactory6 factory, int index)
    {
        for (uint i = 0; factory.EnumAdapterByGpuPreference(i, GpuPreference.HighPerformance, out IDXGIAdapter1? adapter).Success && adapter != null; i++)
        {
            if ((adapter.Description1.Flags & AdapterFlags.Software) == 0 && D3D12.IsSupported(adapter, FeatureLevel.Level_11_0) && index-- == 0)
                return adapter;
            adapter.Dispose();
        }
        throw new PlatformNotSupportedException("No matching D3D12 hardware adapter.");
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        owned.Push(resource);
        return resource;
    }

    private ID3D12PipelineState Kernel(string name)
    {
        using Stream stream = typeof(ComputeDevice).Assembly.GetManifestResourceStream(name + ".dxil")
            ?? throw new InvalidOperationException("Missing embedded compute shader: " + name);
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Own(device.CreateComputePipelineState(new ComputePipelineStateDescription { RootSignature = root, ComputeShader = bytes }));
    }

    private ID3D12Resource Buffer(int bytes, HeapType heap, ResourceStates state) =>
        device.CreateCommittedResource(heap, ResourceDescription.Buffer((ulong)bytes,
            state == ResourceStates.UnorderedAccess ? ResourceFlags.AllowUnorderedAccess : ResourceFlags.None), state);

    internal ID3D12Resource UploadBuffer(int elements) =>
        Buffer(checked(elements * 4), HeapType.Upload, ResourceStates.GenericRead);

    internal ID3D12Resource Table(int entries, uint mask) =>
        Buffer(checked(4 * ((int)mask + 1 + entries * 2)), HeapType.Default, ResourceStates.UnorderedAccess);

    internal async ValueTask<ID3D12Resource> UploadAsync(uint[] data)
    {
        using var source = UploadBuffer(data.Length);
        source.SetData<uint>(data);
        var resource = Buffer(data.Length * 4, HeapType.Default, ResourceStates.CopyDest);
        try
        {
            Begin();
            commands.CopyBufferRegion(resource, 0, source, 0, (ulong)data.Length * 4);
            commands.ResourceBarrierTransition(resource, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource);
            await SubmitAsync().ConfigureAwait(false);
            return resource;
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    private void Begin()
    {
        allocator.Reset();
        commands.Reset(allocator);
    }

    private async ValueTask SubmitAsync()
    {
        commands.Close();
        queue.ExecuteCommandList(commands);
        queue.Signal(fence, ++serial).CheckError();
        if (fence.CompletedValue < serial)
        {
            // Never release in-flight buffers on cancellation. Observe it after the fence.
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ThreadPool.RegisterWaitForSingleObject(completed,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), ready, Timeout.Infinite, true);
            try
            {
                fence.SetEventOnCompletion(serial, completed.SafeWaitHandle.DangerousGetHandle()).CheckError();
                await ready.Task.ConfigureAwait(false);
            }
            finally
            {
                registration.Unregister(null);
            }
        }
        if (fence.CompletedValue == ulong.MaxValue)
            throw new InvalidOperationException("DirectCompute device removed.");
    }

    internal async ValueTask<Hit[]?> RunAsync(ID3D12Resource data, ID3D12Resource targets, ID3D12Resource bases,
        ID3D12Resource table, DispatchParameters parameters)
    {
        Begin();
        commands.SetComputeRootSignature(root);
        SetParameters(parameters);
        commands.SetComputeRootShaderResourceView(1, data.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(2, targets.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(3, bases.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(4, table.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(5, output.GPUVirtualAddress);
        Dispatch(clear, parameters.ClearTable != 0 ? parameters.BucketMask + 1 : 1);
        commands.ResourceBarrierUnorderedAccessView(output);
        if (parameters.ClearTable != 0)
        {
            commands.ResourceBarrierUnorderedAccessView(table);
            Dispatch(build!, parameters.LeftCount);
            commands.ResourceBarrierUnorderedAccessView(table);
        }
        if (parameters.Split < parameters.Width)
            Dispatch(join!, parameters.RightCount * parameters.TargetCount);
        else
            Dispatch(scan, parameters.LeftCount);
        commands.ResourceBarrierTransition(output, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
        commands.CopyBufferRegion(readback, 0, output, 0, OutputBytes);
        commands.ResourceBarrierTransition(output, ResourceStates.CopySource, ResourceStates.UnorderedAccess);
        await SubmitAsync().ConfigureAwait(false);
        return ReadMatches();
    }

    private unsafe void SetParameters(DispatchParameters parameters) =>
        commands.SetComputeRoot32BitConstants(0, (uint)sizeof(DispatchParameters) / 4, (nint)(&parameters), 0);

    private void Dispatch(ID3D12PipelineState kernel, uint count)
    {
        commands.SetPipelineState(kernel);
        commands.Dispatch((count + 255) / 256, 1, 1);
    }

    private unsafe Hit[]? ReadMatches()
    {
        void* data;
        readback.Map(0, null, &data).CheckError();
        try
        {
            var buffer = new ReadOnlySpan<uint>(data, OutputBytes / 4);
            if (buffer[1] != 0 || buffer[0] > Capacity)
                return null;
            return MemoryMarshal.Cast<uint, Hit>(buffer.Slice(2, (int)buffer[0] * 3)).ToArray();
        }
        finally
        {
            readback.Unmap(0);
        }
    }

    public void Dispose()
    {
        while (owned.TryPop(out IDisposable? item))
            item.Dispose();
    }
}
