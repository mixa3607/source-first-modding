using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;

namespace Sfm.Tools.Utils.CommandLine;

public static class CommandExtensions
{
    extension(Command command)
    {
        public void SetAction<T>(IServiceCollection serviceCollection,
            Func<T, ParseResult, int> action) where T : class
        {
            command.SetAction(args =>
            {
                using var services = serviceCollection.BuildServiceProvider();
                var service = services.GetRequiredService<T>();
                return action(service, args);
            });
        }

        public void SetAction<T>(IServiceCollection serviceCollection,
            Func<T, ParseResult, CancellationToken, Task<int>> action) where T : class
        {
            command.SetAction(async (args, ct) =>
            {
                await using var services = serviceCollection.BuildServiceProvider();
                var service = services.GetRequiredService<T>();
                return await action(service, args, ct);
            });
        }

        public Command AddCommand(Command childCommand)
        {
            command.Add(childCommand);
            return childCommand;
        }

        public Command AddCommand(string name, string? description = null)
        {
            return command.AddCommand(new Command(name, description));
        }

        public Option<T> AddOption<T>(Option<T> option)
        {
            command.Add(option);
            return option;
        }

        public Option<T> AddOption<T>(string name, params string[] aliases)
        {
            return command.AddOption(new Option<T>(name, aliases));
        }

        public Argument<T> AddArgument<T>(Argument<T> option)
        {
            command.Add(option);
            return option;
        }

        public Argument<T> AddArgument<T>(string name)
        {
            return command.AddArgument(new Argument<T>(name));
        }
    }
}
