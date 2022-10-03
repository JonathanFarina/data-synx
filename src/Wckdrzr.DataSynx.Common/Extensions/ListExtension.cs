using System;
namespace Wckdrzr.DataSynx.Common.Extensions
{
    public static class ListExtension
    {
        public static void Resize<T>(this List<T> list, int size)
        {
            int cur = list.Count;
            if (size < cur)
                list.RemoveRange(size, cur - size);
        }
    }
}

