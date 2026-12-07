using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace MelodyBrain.JellyfinPlugin.Api;

public sealed class InstantMixStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<InstantMixMiddleware>();
            next(app);
        };
    }
}
