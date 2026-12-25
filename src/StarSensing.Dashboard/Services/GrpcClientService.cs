using Grpc.Core;
using Grpc.Net.Client;
using StarSensing.Core.Protos;

namespace StarSensing.Dashboard.Services;

public class GrpcClientService
{
    private GrpcChannel? _channel;
    public SensingService.SensingServiceClient? Client { get; private set; }

    public void Connect(string? url = null)
    {
        var target = string.IsNullOrWhiteSpace(url) ? DashboardConfig.EngineGrpcUrl : url;
        _channel = GrpcChannel.ForAddress(target);
        Client = new SensingService.SensingServiceClient(_channel);
    }
}
