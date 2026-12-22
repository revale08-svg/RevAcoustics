using System;
using System.Linq.Expressions;
using System.Reflection;

namespace Revale.Acoustics
{
    /// <summary>Resolve once at initialization; typed reads never box value-type fields.</summary>
    internal static class CompiledField
    {
        public static Func<object, T> Getter<T>(FieldInfo field)
        {
            if (field == null || field.DeclaringType == null) return null;
            try
            {
                ParameterExpression obj = Expression.Parameter(typeof(object), "o");
                MemberExpression value = Expression.Field(Expression.Convert(obj, field.DeclaringType), field);
                Expression body = value.Type == typeof(T) ? (Expression)value : Expression.Convert(value, typeof(T));
                return Expression.Lambda<Func<object, T>>(body, obj).Compile();
            }
            catch
            {
                return null;
            }
        }
    }
}
