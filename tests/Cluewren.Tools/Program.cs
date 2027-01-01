using System.Globalization;
using Cluewren.Sandbox;
using Cluewren.Tools;

return args.FirstOrDefault() switch
{
    "hold" => await Hold.Run(args[1]),
    "spin" => Spin.Run(double.Parse(args[1], CultureInfo.InvariantCulture), int.Parse(args[2], CultureInfo.InvariantCulture)),
    "materialize" => await Materialize.Run(args),
    "test-pipes" when OperatingSystem.IsWindows() => TestPipes.Run(args[1], Guid.Parse(args[2])),
    "idle" => Idle.Run(),
    _ => 1,
};
