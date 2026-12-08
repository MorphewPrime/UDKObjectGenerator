using System;
using System.Collections.Generic;
using System.IO;

namespace RLUPKT.Core.UTypes
{
    // List wrapper with Unreal array serialization methods
    public class TArray<T> : List<T>, IUESerializable where T : new()
	{
		private Func<T> Constructor = null;

		public TArray() : base() {}

		public TArray(Func<T> InConstructor) : base()
		{
			Constructor = InConstructor;
		}

		public void Deserialize(BinaryReader Reader)
		{
			var Length = Reader.ReadInt32();
			if (Length < 0)
			{
				throw new InvalidDataException($"Bad array length {Length} at offset {Reader.BaseStream.Position - 4}");
			}

			Clear();
			// Grow as elements are read: a garbage length must not reserve gigabytes up front
			Capacity = Math.Min(Length, 1024);

			for (var i = 0; i < Length; i++)
			{
				var Elem = Constructor != null ? Constructor() : new T();
				Elem = (T)(GenericSerializer.Deserialize(Elem, Reader));
				Add(Elem);
			}
		}
    }
}
