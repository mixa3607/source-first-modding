using System.CommandLine;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Utils.CommandLine;

public static class SfmToolsCommandExtensions
{
    extension(Command command)
    {
        public Option<string> AddAssemblyOption(
            string description = "Target assembly name without .dll (defaults to Assembly-CSharp)") =>
            command.AddOption(new Option<string>("--assembly")
            {
                Description = description,
                DefaultValueFactory = _ => "Assembly-CSharp",
            });
    }
}
