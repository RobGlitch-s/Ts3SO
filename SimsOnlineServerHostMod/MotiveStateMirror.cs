using System;
using System.Reflection;

namespace SimsOnlineServerHost
{
    // Copies authoritative presentation state without executing a local motive update.
    // Motives.SetValue clamps to local tuning and ignores frozen/disabled motives;
    // Motive.Value also ignores writes when tuning is insatiable. Neither is a state-copy API.
    // These two fields are the engine's stored value and its displayed value. Resolve lazily,
    // validate their shape before writing, and preserve all local simulation/tuning flags.
    public static class MotiveStateMirror
    {
        private sealed class Fields
        {
            internal readonly Type Type;
            internal readonly FieldInfo Value;
            internal readonly FieldInfo UI;

            internal Fields(Type type, FieldInfo value, FieldInfo ui)
            {
                Type = type;
                Value = value;
                UI = ui;
            }
        }

        private static Fields sFields;

        private static FieldInfo FindFloatField(Type type, string name)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (field == null) continue;
                if (field.FieldType != typeof(float) || field.IsInitOnly || field.IsLiteral)
                    throw new InvalidOperationException("Motive storage has incompatible field " + name);
                return field;
            }
            throw new InvalidOperationException("Motive storage is missing field " + name);
        }

        public static void Write(object motive, float authoritativeValue)
        {
            if (motive == null) throw new ArgumentNullException("motive");
            if (float.IsNaN(authoritativeValue) || float.IsInfinity(authoritativeValue))
                throw new ArgumentException("Authoritative motive must be finite.", "authoritativeValue");

            Type type = motive.GetType();
            Fields fields = sFields;
            if (fields == null || fields.Type != type)
            {
                FieldInfo value = FindFloatField(type, "mValue");
                FieldInfo ui = FindFloatField(type, "mUIValue");
                fields = new Fields(type, value, ui);
                sFields = fields;
            }

            float oldValue = (float)fields.Value.GetValue(motive);
            float oldUI = (float)fields.UI.GetValue(motive);
            try
            {
                fields.Value.SetValue(motive, authoritativeValue);
                fields.UI.SetValue(motive, authoritativeValue);
                if ((float)fields.Value.GetValue(motive) != authoritativeValue || (float)fields.UI.GetValue(motive) != authoritativeValue)
                    throw new InvalidOperationException("Authoritative motive readback did not match.");
            }
            catch (Exception failure)
            {
                // No engine call or yield occurs between the two stores. Still restore both if
                // reflection/storage changes underneath this build, and expose any failed restore.
                bool restored = true;
                try { fields.Value.SetValue(motive, oldValue); }
                catch (Exception) { restored = false; }
                try { fields.UI.SetValue(motive, oldUI); }
                catch (Exception) { restored = false; }
                try
                {
                    if (!((float)fields.Value.GetValue(motive)).Equals(oldValue) || !((float)fields.UI.GetValue(motive)).Equals(oldUI))
                        restored = false;
                }
                catch (Exception) { restored = false; }
                throw new InvalidOperationException(restored ? "Motive mirror failed; original storage restored." : "Motive mirror failed; storage restore failed.", failure);
            }
        }
    }
}
