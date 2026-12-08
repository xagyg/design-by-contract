using System;

namespace DesignByContract
{
    /// <summary>How much contract checking is done. Each level includes the ones before it.</summary>
    public enum ContractLevel
    {
        /// <summary>No checks.</summary>
        None = 0,

        /// <summary>[Requires] only.</summary>
        Preconditions = 1,

        /// <summary>[Requires] and [Ensures].</summary>
        PreAndPost = 2,

        /// <summary>[Requires], [Ensures] and [Invariant].</summary>
        All = 3,
    }

    /// <summary>
    /// Runtime switch for contract checking. The build-time <c>&lt;ContractLevel&gt;</c> decides which
    /// checks are woven into an assembly at all; this level can turn woven checks off (or back on) while
    /// the program runs, for every assembly in the process. The checks that run are the lower of the two.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="ContractLevel.All"/>, so out of the box each assembly runs exactly what it
    /// was built with. The <c>DBC_CONTRACT_LEVEL</c> environment variable, read at startup, overrides the
    /// default. Turning postconditions off also skips the <c>Old</c> snapshot.
    /// </remarks>
    public static class ContractSettings
    {
        /// <summary>Environment variable read at startup: None, Preconditions, PreAndPost or All.</summary>
        public const string EnvironmentVariable = "DBC_CONTRACT_LEVEL";

        /// <summary>The setting <see cref="Configure"/> reads, e.g. from appsettings.json.</summary>
        public const string ConfigurationKey = "DesignByContract:Level";

        /// <summary>The current runtime level. Changing it takes effect for the next check.</summary>
        public static ContractLevel Level
        {
            get => (ContractLevel)ContractRuntime.CurrentLevel;
            set
            {
                if (!Enum.IsDefined(typeof(ContractLevel), value))
                {
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown contract level.");
                }

                ContractRuntime.CurrentLevel = (int)value;
            }
        }

        /// <summary>
        /// Sets <see cref="Level"/> from any configuration source, without a dependency on it. With
        /// Microsoft.Extensions.Configuration: <c>ContractSettings.Configure(key =&gt; configuration[key])</c>,
        /// which reads <c>"DesignByContract": { "Level": "Preconditions" }</c> from appsettings.json.
        /// Does nothing when the setting is missing; throws when it is not a valid level.
        /// </summary>
        public static void Configure(Func<string, string?> getSetting)
        {
            if (getSetting is null)
            {
                throw new ArgumentNullException(nameof(getSetting));
            }

            var text = getSetting(ConfigurationKey);
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            if (!TryParse(text!, out var level))
            {
                throw new FormatException($"'{text}' is not a contract level. Use None, Preconditions, PreAndPost or All.");
            }

            Level = level;
        }

        internal static ContractLevel FromEnvironment()
        {
            try
            {
                var text = Environment.GetEnvironmentVariable(EnvironmentVariable);
                return text != null && TryParse(text, out var level) ? level : ContractLevel.All;
            }
            catch (System.Security.SecurityException)
            {
                return ContractLevel.All;
            }
        }

        private static bool TryParse(string text, out ContractLevel level) =>
            Enum.TryParse(text.Trim(), ignoreCase: true, out level) && Enum.IsDefined(typeof(ContractLevel), level);
    }
}
