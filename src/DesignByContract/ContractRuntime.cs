using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;

namespace DesignByContract
{
    /// <summary>
    /// Runtime support for woven code. Not meant to be called directly.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class ContractRuntime
    {
        /// <summary>
        /// The runtime contract level as an int, read by every woven check. Set it through
        /// <see cref="ContractSettings.Level"/>.
        /// </summary>
        public static int CurrentLevel = (int)ContractSettings.FromEnvironment();

        [ThreadStatic] private static int checkDepth;
        [ThreadStatic] private static List<object>? activeObjects;

        /// <summary>
        /// Starts evaluating contracts. Returns false when a contract is already being evaluated on
        /// this thread, so contracts are not checked while contracts run (as in Eiffel).
        /// </summary>
        public static bool BeginCheck()
        {
            if (checkDepth > 0)
            {
                return false;
            }

            checkDepth++;
            return true;
        }

        /// <summary>Ends a contract evaluation started by <see cref="BeginCheck"/>.</summary>
        public static void EndCheck() => checkDepth--;

        /// <summary>
        /// Records that a public member of <paramref name="target"/> is running. Returns true for the
        /// outermost call, which is the only one whose invariants are checked.
        /// </summary>
        public static bool EnterObject(object target)
        {
            var active = activeObjects ??= new List<object>();
            for (var i = 0; i < active.Count; i++)
            {
                if (ReferenceEquals(active[i], target))
                {
                    return false;
                }
            }

            active.Add(target);
            return true;
        }

        /// <summary>Ends a call recorded by <see cref="EnterObject"/>.</summary>
        public static void ExitObject(object target, bool outermost)
        {
            if (!outermost || activeObjects is null)
            {
                return;
            }

            for (var i = activeObjects.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(activeObjects[i], target))
                {
                    activeObjects.RemoveAt(i);
                    return;
                }
            }
        }

        public static void PreconditionFailed(string member, string contract)
        {
            var (type, method, display) = Split(member);
            throw new PreconditionViolationException(type, method, display, contract);
        }

        public static void PostconditionFailed(string member, string contract)
        {
            var (type, method, display) = Split(member);
            throw new PostconditionViolationException(type, method, display, contract);
        }

        public static void InvariantFailed(string member, string contract)
        {
            var (type, method, display) = Split(member);
            throw new InvariantViolationException(type, method, display, contract);
        }

        /// <summary>Woven code passes "FullTypeName|MethodName|Display".</summary>
        private static (string type, string method, string display) Split(string member)
        {
            var parts = member.Split(new[] { '|' }, 3);
            return parts.Length == 3 ? (parts[0], parts[1], parts[2]) : ("", "", member);
        }

        /// <summary>Runs <paramref name="check"/> after <paramref name="task"/> completes successfully.</summary>
        public static async Task WhenCompleted(Task task, object[] state, Action<object[]> check)
        {
            await task;
            check(state);
        }

        /// <summary>Runs <paramref name="check"/> on the result after <paramref name="task"/> completes successfully.</summary>
        public static async Task<T> WhenCompleted<T>(Task<T> task, object[] state, Action<object[], T> check)
        {
            var result = await task;
            check(state, result);
            return result;
        }
    }
}
