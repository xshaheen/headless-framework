// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.EntityFramework;

[PublicAPI]
public static class MoneyConfiguration
{
    extension<TEntity>(EntityTypeBuilder<TEntity> builder)
        where TEntity : class
    {
        /// <summary>
        /// Maps a <see cref="Money"/> property as an EF Core complex property with an amount and a currency column.
        /// </summary>
        /// <param name="propertyExpression">The property to map.</param>
        /// <param name="amountColumnName">The amount column's name.</param>
        /// <param name="codeColumnName">The currency code column's name.</param>
        /// <param name="codeMaxLength">The currency code column's maximum length.</param>
        /// <param name="isRequired">
        /// <see langword="null"/> follows the property's C# nullability. <see langword="false"/> makes both columns
        /// nullable, and a row that holds no value reads back as <see langword="null"/>. <see langword="true"/> makes
        /// both columns not nullable.
        /// </param>
        public void HasComplexMoney(
            Expression<Func<TEntity, Money?>> propertyExpression,
            string amountColumnName = "Amount",
            string codeColumnName = "Currency",
            int codeMaxLength = 3,
            bool? isRequired = null
        )
        {
            builder.ComplexProperty(propertyExpression, b =>
            {
                b.Property(x => x.CurrencyCode).IsRequired().HasColumnName(codeColumnName).HasMaxLength(codeMaxLength);

                b.Property(x => x.Amount).HasPrecision(32, 10).IsRequired().HasColumnName(amountColumnName);

                if (isRequired.HasValue)
                {
                    b.IsRequired(isRequired.Value);
                }
            });
        }

        /// <summary>
        /// Maps a <see cref="Money"/> property as an EF Core complex property with an amount and a currency column.
        /// </summary>
        /// <param name="propertyName">The name of the property to map.</param>
        /// <param name="amountColumnName">The amount column's name.</param>
        /// <param name="codeColumnName">The currency code column's name.</param>
        /// <param name="codeMaxLength">The currency code column's maximum length.</param>
        /// <param name="isRequired">
        /// <see langword="null"/> follows the property's C# nullability. <see langword="false"/> makes both columns
        /// nullable, and a row that holds no value reads back as <see langword="null"/>. <see langword="true"/> makes
        /// both columns not nullable.
        /// </param>
        public void HasComplexMoney(
            string propertyName,
            string amountColumnName = "Amount",
            string codeColumnName = "Currency",
            int codeMaxLength = 3,
            bool? isRequired = null
        )
        {
            builder.ComplexProperty(propertyName, b =>
            {
                b.Property(nameof(Money.CurrencyCode))
                    .IsRequired()
                    .HasColumnName(codeColumnName)
                    .HasMaxLength(codeMaxLength);

                b.Property(nameof(Money.Amount)).HasPrecision(32, 10).IsRequired().HasColumnName(amountColumnName);

                if (isRequired.HasValue)
                {
                    b.IsRequired(isRequired.Value);
                }
            });
        }

        public void OwnsMoney(
            Expression<Func<TEntity, Money?>> propertyExpression,
            string amountColumnName = "Amount",
            string codeColumnName = "Currency",
            int codeMaxLength = 3,
            bool isRequired = true
        )
        {
            builder.OwnsOne(propertyExpression, b =>
            {
                b.Property(x => x.CurrencyCode)
                    .IsRequired(isRequired)
                    .HasColumnName(codeColumnName)
                    .HasMaxLength(codeMaxLength);

                b.Property(x => x.Amount).HasPrecision(32, 10).IsRequired(isRequired).HasColumnName(amountColumnName);
            });
        }

        public void OwnsMoney(
            Type entityType,
            string propertyName,
            string amountColumnName = "Amount",
            string codeColumnName = "Currency",
            int codeMaxLength = 3,
            bool isRequired = true
        )
        {
            builder.OwnsOne(entityType, propertyName, b =>
            {
                b.Property(nameof(Money.CurrencyCode))
                    .IsRequired(isRequired)
                    .HasColumnName(codeColumnName)
                    .HasMaxLength(codeMaxLength);

                b.Property(nameof(Money.Amount))
                    .HasPrecision(32, 10)
                    .IsRequired(isRequired)
                    .HasColumnName(amountColumnName);
            });
        }
    }
}
